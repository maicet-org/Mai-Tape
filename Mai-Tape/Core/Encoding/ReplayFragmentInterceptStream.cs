using System.Buffers.Binary;
using System.Diagnostics;
using System.IO;
using System.Text;

namespace MaiTape.Core.Encoding;

internal sealed class ReplayFragmentInterceptStream : Stream
{
    private const int InitialWindowCapacity = 1024 * 1024;
    private const long MinFallbackDurationHns = 1_000_000L;   // 100 ms
    private const long MaxFallbackDurationHns = 150_000_000L; // 15 s

    private readonly ReplayBuffer _replayBuffer;
    private readonly object _lock = new();
    private readonly Stopwatch _clock = Stopwatch.StartNew();

    private byte[] _window = new byte[InitialWindowCapacity];
    private long _windowBaseOffset;
    private int _windowLength;
    private long _logicalPosition;
    private long _logicalLength;

    private bool _initCaptured;
    private uint _videoTrackId;
    private uint _videoTimescale;
    private uint _defaultVideoSampleDuration;
    private long _lastFragmentTicks;

    public ReplayFragmentInterceptStream(ReplayBuffer replayBuffer)
    {
        _replayBuffer = replayBuffer;
        _lastFragmentTicks = _clock.ElapsedTicks;
    }

    public override bool CanRead => true;
    public override bool CanSeek => true;
    public override bool CanWrite => true;

    public override long Length
    {
        get
        {
            lock (_lock)
            {
                return _logicalLength;
            }
        }
    }

    public override long Position
    {
        get
        {
            lock (_lock)
            {
                return _logicalPosition;
            }
        }
        set
        {
            lock (_lock)
            {
                _logicalPosition = Math.Max(0, value);
            }
        }
    }

    public void Reset()
    {
        lock (_lock)
        {
            _windowBaseOffset = 0;
            _windowLength = 0;
            _logicalPosition = 0;
            _logicalLength = 0;
            _initCaptured = false;
            _videoTrackId = 0;
            _videoTimescale = 0;
            _defaultVideoSampleDuration = 0;
            _lastFragmentTicks = _clock.ElapsedTicks;
        }

        _replayBuffer.Clear();
    }

    public override void Flush()
    {
    }

    public override long Seek(long offset, SeekOrigin origin)
    {
        lock (_lock)
        {
            long target = origin switch
            {
                SeekOrigin.Begin => offset,
                SeekOrigin.Current => _logicalPosition + offset,
                SeekOrigin.End => _logicalLength + offset,
                _ => throw new ArgumentOutOfRangeException(nameof(origin))
            };

            if (target < 0)
            {
                throw new IOException("No se puede posicionar el flujo antes del inicio.");
            }

            _logicalPosition = target;
            return _logicalPosition;
        }
    }

    public override void SetLength(long value)
    {
        lock (_lock)
        {
            if (value < 0)
            {
                throw new ArgumentOutOfRangeException(nameof(value));
            }

            if (value >= _logicalLength)
            {
                _logicalLength = value;
                return;
            }

            _logicalLength = value;
            if (value >= _windowBaseOffset)
            {
                _windowLength = Math.Min(_windowLength, (int)(value - _windowBaseOffset));
            }

            if (_logicalPosition > _logicalLength)
            {
                _logicalPosition = _logicalLength;
            }
        }
    }

    public override int Read(byte[] buffer, int offset, int count)
    {
        ValidateBufferArgs(buffer, offset, count);
        if (count == 0)
        {
            return 0;
        }

        lock (_lock)
        {
            if (_logicalPosition >= _logicalLength)
            {
                return 0;
            }

            int available = (int)Math.Min(count, _logicalLength - _logicalPosition);
            int copied = 0;

            if (_logicalPosition < _windowBaseOffset)
            {
                int zeroFill = (int)Math.Min(available, _windowBaseOffset - _logicalPosition);
                Array.Clear(buffer, offset, zeroFill);
                copied += zeroFill;
                _logicalPosition += zeroFill;
            }

            int remaining = available - copied;
            if (remaining > 0)
            {
                int windowOffset = (int)(_logicalPosition - _windowBaseOffset);
                int windowAvail = Math.Max(0, _windowLength - windowOffset);
                int toCopy = Math.Min(remaining, windowAvail);

                if (toCopy > 0)
                {
                    Buffer.BlockCopy(_window, windowOffset, buffer, offset + copied, toCopy);
                    copied += toCopy;
                    _logicalPosition += toCopy;
                }

                int tailZero = remaining - toCopy;
                if (tailZero > 0)
                {
                    Array.Clear(buffer, offset + copied, tailZero);
                    copied += tailZero;
                    _logicalPosition += tailZero;
                }
            }

            return copied;
        }
    }

    public override void Write(byte[] buffer, int offset, int count)
    {
        ValidateBufferArgs(buffer, offset, count);
        if (count == 0)
        {
            return;
        }

        byte[]? capturedInit = null;
        List<(byte[] Data, long DurationHns, long StreamOffset)>? harvestedFragments = null;

        lock (_lock)
        {
            long writeStart = _logicalPosition;
            long writeEnd = writeStart + count;

            _logicalPosition = writeEnd;
            if (writeEnd > _logicalLength)
            {
                _logicalLength = writeEnd;
            }

            // Ignorar reescrituras de encabezado por debajo de la ventana activa (p. ej. al cerrar/finalizar el sink).
            if (writeEnd <= _windowBaseOffset)
            {
                return;
            }

            if (writeStart < _windowBaseOffset)
            {
                int skip = (int)(_windowBaseOffset - writeStart);
                writeStart = _windowBaseOffset;
                offset += skip;
                count -= skip;
            }

            int relStart = (int)(writeStart - _windowBaseOffset);
            int relEnd = relStart + count;

            EnsureWindowCapacityLocked(relEnd);

            if (relStart > _windowLength)
            {
                Array.Clear(_window, _windowLength, relStart - _windowLength);
            }

            Buffer.BlockCopy(buffer, offset, _window, relStart, count);
            if (relEnd > _windowLength)
            {
                _windowLength = relEnd;
            }

            (capturedInit, harvestedFragments) = TryParseAndHarvestLocked();
        }

        if (capturedInit is not null)
        {
            _replayBuffer.SetInitSegment(capturedInit);
        }

        if (harvestedFragments is not null)
        {
            foreach ((byte[] data, long durationHns, long streamOffset) in harvestedFragments)
            {
                _replayBuffer.AddFragment(data, durationHns, streamOffset);
            }
        }
    }

    /// <summary>
    /// Permite recolectar cualquier fragmento completo pendiente cuando el escritor termina un ciclo o se detiene.
    /// </summary>
    public void FlushPendingFragment()
    {
        List<(byte[] Data, long DurationHns, long StreamOffset)>? harvested = null;

        lock (_lock)
        {
            if (!_initCaptured || _windowLength < 16)
            {
                return;
            }

            harvested = HarvestFragmentsLocked(allowImmediateMoofMdat: true);
        }

        if (harvested is not null)
        {
            foreach ((byte[] data, long durationHns, long streamOffset) in harvested)
            {
                _replayBuffer.AddFragment(data, durationHns, streamOffset);
            }
        }
    }

    private (byte[]? InitSegment, List<(byte[] Data, long DurationHns, long StreamOffset)>? Fragments) TryParseAndHarvestLocked()
    {
        byte[]? initSegment = null;

        if (!_initCaptured)
        {
            initSegment = TryCaptureInitSegmentLocked();
            if (!_initCaptured)
            {
                return (null, null);
            }
        }

        List<(byte[] Data, long DurationHns, long StreamOffset)>? fragments = HarvestFragmentsLocked(allowImmediateMoofMdat: true);
        return (initSegment, fragments);
    }

    private byte[]? TryCaptureInitSegmentLocked()
    {
        int pos = 0;
        bool sawMoov = false;

        while (TryReadTopBoxHeader(_window, pos, _windowLength, out int headerSize, out long boxSize, out uint fourCc))
        {
            if (fourCc == FourCc("styp") || fourCc == FourCc("moof") || fourCc == FourCc("sidx"))
            {
                if (!sawMoov || pos == 0)
                {
                    return null;
                }

                byte[] initData = new byte[pos];
                Buffer.BlockCopy(_window, 0, initData, 0, pos);
                ParseMoovMetadata(initData);

                ConsumeWindowPrefixLocked(pos);
                _initCaptured = true;
                _lastFragmentTicks = _clock.ElapsedTicks;
                return initData;
            }

            if (fourCc == FourCc("moov"))
            {
                sawMoov = true;
            }

            if (boxSize < headerSize || pos + boxSize > _windowLength)
            {
                return null;
            }

            pos += (int)boxSize;
        }

        return null;
    }

    private List<(byte[] Data, long DurationHns, long StreamOffset)>? HarvestFragmentsLocked(bool allowImmediateMoofMdat)
    {
        List<(byte[] Data, long DurationHns, long StreamOffset)>? result = null;

        while (_windowLength >= 8)
        {
            int pos = 0;
            int moofOffset = -1;
            int moofLength = 0;
            int mdatOffset = -1;
            int mdatLength = 0;
            int harvestEnd = -1;
            bool sawNextFragmentStart = false;

            while (TryReadTopBoxHeader(_window, pos, _windowLength, out int headerSize, out long boxSize, out uint fourCc))
            {
                if (fourCc == FourCc("mfra"))
                {
                    // Caja de índice final generada en Finalize(); descartamos su contenido sin interrumpir el buffer.
                    if (boxSize >= headerSize && pos + boxSize <= _windowLength)
                    {
                        ConsumeWindowPrefixLocked(pos + (int)boxSize);
                        pos = 0;
                        continue;
                    }

                    break;
                }

                if (moofOffset >= 0 && mdatOffset >= 0 && (fourCc == FourCc("styp") || fourCc == FourCc("moof")))
                {
                    harvestEnd = pos;
                    sawNextFragmentStart = true;
                    break;
                }

                if (boxSize < headerSize || pos + boxSize > _windowLength)
                {
                    break;
                }

                int intBoxSize = (int)boxSize;

                if (fourCc == FourCc("moof") && moofOffset < 0)
                {
                    moofOffset = pos;
                    moofLength = intBoxSize;
                }
                else if (fourCc == FourCc("mdat") && moofOffset >= 0 && mdatOffset < 0)
                {
                    mdatOffset = pos;
                    mdatLength = intBoxSize;
                    if (allowImmediateMoofMdat && mdatLength > headerSize)
                    {
                        harvestEnd = pos + intBoxSize;
                        break;
                    }
                }

                pos += intBoxSize;
            }

            if (harvestEnd <= 0 || (!sawNextFragmentStart && !allowImmediateMoofMdat))
            {
                break;
            }

            byte[] fragBytes = new byte[harvestEnd];
            Buffer.BlockCopy(_window, 0, fragBytes, 0, harvestEnd);

            long streamOffset = _windowBaseOffset;
            long durationHns = ComputeFragmentDurationHnsLocked(fragBytes, moofOffset, moofLength);
            ConsumeWindowPrefixLocked(harvestEnd);

            result ??= new List<(byte[], long, long)>(2);
            result.Add((fragBytes, durationHns, streamOffset));
        }

        return result;
    }

    private long ComputeFragmentDurationHnsLocked(byte[] fragmentBytes, int moofOffset, int moofLength)
    {
        long nowTicks = _clock.ElapsedTicks;
        long elapsedTicks = Math.Max(0, nowTicks - _lastFragmentTicks);
        _lastFragmentTicks = nowTicks;

        if (_videoTimescale > 0 && moofOffset >= 0 && moofLength >= 8)
        {
            ulong totalUnits = ExtractMoofVideoDurationUnits(
                fragmentBytes.AsSpan(moofOffset, moofLength),
                _videoTrackId,
                _defaultVideoSampleDuration);

            if (totalUnits > 0)
            {
                double hns = (totalUnits * (double)ReplayBuffer.HnsPerSecond) / _videoTimescale;
                if (hns >= 100_000.0 && hns <= 300_000_000.0)
                {
                    return (long)Math.Round(hns);
                }
            }
        }

        long fallbackHns = (long)(elapsedTicks * (ReplayBuffer.HnsPerSecond / (double)Stopwatch.Frequency));
        return Math.Clamp(fallbackHns, MinFallbackDurationHns, MaxFallbackDurationHns);
    }

    private void ParseMoovMetadata(ReadOnlySpan<byte> initSegment)
    {
        int pos = 0;
        while (TryReadBox(initSegment, pos, out int headerSize, out int boxSize, out uint fourCc))
        {
            if (fourCc == FourCc("moov"))
            {
                ParseMoovChildren(initSegment.Slice(pos + headerSize, boxSize - headerSize));
                return;
            }

            pos += boxSize;
        }
    }

    private void ParseMoovChildren(ReadOnlySpan<byte> moovPayload)
    {
        uint fallbackTrackId = 0;
        uint fallbackTimescale = 0;
        var trexDefaults = new Dictionary<uint, uint>();

        int pos = 0;
        while (TryReadBox(moovPayload, pos, out int headerSize, out int boxSize, out uint fourCc))
        {
            ReadOnlySpan<byte> payload = moovPayload.Slice(pos + headerSize, boxSize - headerSize);

            if (fourCc == FourCc("trak"))
            {
                (uint trackId, uint timescale, uint handlerType) = ParseTrak(payload);
                if (handlerType == FourCc("vide") && timescale > 0)
                {
                    _videoTrackId = trackId;
                    _videoTimescale = timescale;
                }
                else if (fallbackTimescale == 0 && timescale > 0)
                {
                    fallbackTrackId = trackId;
                    fallbackTimescale = timescale;
                }
            }
            else if (fourCc == FourCc("mvex"))
            {
                ParseMvex(payload, trexDefaults);
            }

            pos += boxSize;
        }

        if (_videoTimescale == 0 && fallbackTimescale > 0)
        {
            _videoTrackId = fallbackTrackId;
            _videoTimescale = fallbackTimescale;
        }

        if (_videoTrackId != 0 && trexDefaults.TryGetValue(_videoTrackId, out uint defDur))
        {
            _defaultVideoSampleDuration = defDur;
        }
    }

    private static (uint TrackId, uint Timescale, uint HandlerType) ParseTrak(ReadOnlySpan<byte> trakPayload)
    {
        uint trackId = 0;
        uint timescale = 0;
        uint handlerType = 0;

        int pos = 0;
        while (TryReadBox(trakPayload, pos, out int headerSize, out int boxSize, out uint fourCc))
        {
            ReadOnlySpan<byte> payload = trakPayload.Slice(pos + headerSize, boxSize - headerSize);

            if (fourCc == FourCc("tkhd") && payload.Length >= 4)
            {
                byte version = payload[0];
                int trackIdOffset = version == 1 ? 20 : 12;
                if (payload.Length >= trackIdOffset + 4)
                {
                    trackId = BinaryPrimitives.ReadUInt32BigEndian(payload.Slice(trackIdOffset, 4));
                }
            }
            else if (fourCc == FourCc("mdia"))
            {
                int mPos = 0;
                while (TryReadBox(payload, mPos, out int mHeader, out int mSize, out uint mFourCc))
                {
                    ReadOnlySpan<byte> mPayload = payload.Slice(mPos + mHeader, mSize - mHeader);

                    if (mFourCc == FourCc("mdhd") && mPayload.Length >= 4)
                    {
                        byte version = mPayload[0];
                        int tsOffset = version == 1 ? 20 : 12;
                        if (mPayload.Length >= tsOffset + 4)
                        {
                            timescale = BinaryPrimitives.ReadUInt32BigEndian(mPayload.Slice(tsOffset, 4));
                        }
                    }
                    else if (mFourCc == FourCc("hdlr") && mPayload.Length >= 12)
                    {
                        handlerType = BinaryPrimitives.ReadUInt32BigEndian(mPayload.Slice(8, 4));
                    }

                    mPos += mSize;
                }
            }

            pos += boxSize;
        }

        return (trackId, timescale, handlerType);
    }

    private static void ParseMvex(ReadOnlySpan<byte> mvexPayload, Dictionary<uint, uint> trexDefaults)
    {
        int pos = 0;
        while (TryReadBox(mvexPayload, pos, out int headerSize, out int boxSize, out uint fourCc))
        {
            if (fourCc == FourCc("trex"))
            {
                ReadOnlySpan<byte> payload = mvexPayload.Slice(pos + headerSize, boxSize - headerSize);
                if (payload.Length >= 16)
                {
                    uint trackId = BinaryPrimitives.ReadUInt32BigEndian(payload.Slice(4, 4));
                    uint defaultDuration = BinaryPrimitives.ReadUInt32BigEndian(payload.Slice(12, 4));
                    trexDefaults[trackId] = defaultDuration;
                }
            }

            pos += boxSize;
        }
    }

    private static ulong ExtractMoofVideoDurationUnits(
        ReadOnlySpan<byte> moofBox,
        uint videoTrackId,
        uint globalDefaultDuration)
    {
        if (!TryReadBox(moofBox, 0, out int moofHeader, out int moofSize, out uint moofType) || moofType != FourCc("moof"))
        {
            return 0;
        }

        ReadOnlySpan<byte> moofPayload = moofBox.Slice(moofHeader, moofSize - moofHeader);
        int pos = 0;

        while (TryReadBox(moofPayload, pos, out int headerSize, out int boxSize, out uint fourCc))
        {
            if (fourCc == FourCc("traf"))
            {
                (uint trackId, ulong duration) = ParseTrafDuration(
                    moofPayload.Slice(pos + headerSize, boxSize - headerSize),
                    globalDefaultDuration);

                if (duration > 0 && (videoTrackId == 0 || trackId == videoTrackId))
                {
                    return duration;
                }
            }

            pos += boxSize;
        }

        return 0;
    }

    private static (uint TrackId, ulong DurationUnits) ParseTrafDuration(
        ReadOnlySpan<byte> trafPayload,
        uint globalDefaultDuration)
    {
        uint trackId = 0;
        uint tfhdDefaultDuration = globalDefaultDuration;
        ulong totalDuration = 0;

        int pos = 0;
        while (TryReadBox(trafPayload, pos, out int headerSize, out int boxSize, out uint fourCc))
        {
            ReadOnlySpan<byte> payload = trafPayload.Slice(pos + headerSize, boxSize - headerSize);

            if (fourCc == FourCc("tfhd") && payload.Length >= 8)
            {
                uint flags = BinaryPrimitives.ReadUInt32BigEndian(payload[..4]) & 0x00FFFFFF;
                trackId = BinaryPrimitives.ReadUInt32BigEndian(payload.Slice(4, 4));
                int cursor = 8;

                if ((flags & 0x000001) != 0) cursor += 8; // base_data_offset
                if ((flags & 0x000002) != 0) cursor += 4; // sample_description_index
                if ((flags & 0x000008) != 0 && payload.Length >= cursor + 4)
                {
                    tfhdDefaultDuration = BinaryPrimitives.ReadUInt32BigEndian(payload.Slice(cursor, 4));
                }
            }
            else if (fourCc == FourCc("trun") && payload.Length >= 8)
            {
                uint flags = BinaryPrimitives.ReadUInt32BigEndian(payload[..4]) & 0x00FFFFFF;
                uint sampleCount = BinaryPrimitives.ReadUInt32BigEndian(payload.Slice(4, 4));
                int cursor = 8;

                if ((flags & 0x000001) != 0) cursor += 4; // data_offset
                if ((flags & 0x000004) != 0) cursor += 4; // first_sample_flags

                bool hasDuration = (flags & 0x000100) != 0;
                bool hasSize = (flags & 0x000200) != 0;
                bool hasFlags = (flags & 0x000400) != 0;
                bool hasCto = (flags & 0x000800) != 0;

                if (!hasDuration)
                {
                    totalDuration += (ulong)sampleCount * tfhdDefaultDuration;
                }
                else
                {
                    int entrySize = (hasDuration ? 4 : 0) + (hasSize ? 4 : 0) + (hasFlags ? 4 : 0) + (hasCto ? 4 : 0);
                    for (uint i = 0; i < sampleCount && payload.Length >= cursor + entrySize; i++)
                    {
                        uint dur = BinaryPrimitives.ReadUInt32BigEndian(payload.Slice(cursor, 4));
                        totalDuration += dur;
                        cursor += entrySize;
                    }
                }
            }

            pos += boxSize;
        }

        return (trackId, totalDuration);
    }

    private static bool TryReadTopBoxHeader(
        byte[] buffer,
        int offset,
        int length,
        out int headerSize,
        out long boxSize,
        out uint fourCc)
    {
        headerSize = 8;
        boxSize = 0;
        fourCc = 0;

        if (offset + 8 > length)
        {
            return false;
        }

        uint size32 = BinaryPrimitives.ReadUInt32BigEndian(buffer.AsSpan(offset, 4));
        fourCc = BinaryPrimitives.ReadUInt32BigEndian(buffer.AsSpan(offset + 4, 4));

        if (size32 == 1)
        {
            if (offset + 16 > length)
            {
                return false;
            }

            ulong size64 = BinaryPrimitives.ReadUInt64BigEndian(buffer.AsSpan(offset + 8, 8));
            if (size64 > int.MaxValue)
            {
                return false;
            }

            headerSize = 16;
            boxSize = (long)size64;
            return true;
        }

        boxSize = size32;
        return true;
    }

    private static bool TryReadBox(
        ReadOnlySpan<byte> span,
        int offset,
        out int headerSize,
        out int boxSize,
        out uint fourCc)
    {
        headerSize = 8;
        boxSize = 0;
        fourCc = 0;

        if (offset < 0 || offset + 8 > span.Length)
        {
            return false;
        }

        uint size32 = BinaryPrimitives.ReadUInt32BigEndian(span.Slice(offset, 4));
        fourCc = BinaryPrimitives.ReadUInt32BigEndian(span.Slice(offset + 4, 4));

        if (size32 == 1)
        {
            if (offset + 16 > span.Length)
            {
                return false;
            }

            ulong size64 = BinaryPrimitives.ReadUInt64BigEndian(span.Slice(offset + 8, 8));
            if (size64 < 16 || size64 > (ulong)(span.Length - offset))
            {
                return false;
            }

            headerSize = 16;
            boxSize = (int)size64;
            return true;
        }

        if (size32 < 8 || size32 > (uint)(span.Length - offset))
        {
            return false;
        }

        boxSize = (int)size32;
        return true;
    }

    private static uint FourCc(string code)
    {
        return ((uint)(byte)code[0] << 24)
             | ((uint)(byte)code[1] << 16)
             | ((uint)(byte)code[2] << 8)
             | (byte)code[3];
    }

    private void ConsumeWindowPrefixLocked(int byteCount)
    {
        if (byteCount <= 0)
        {
            return;
        }

        int remaining = _windowLength - byteCount;
        if (remaining > 0)
        {
            Buffer.BlockCopy(_window, byteCount, _window, 0, remaining);
        }

        _windowBaseOffset += byteCount;
        _windowLength = Math.Max(0, remaining);

        if (_windowLength == 0 && _window.Length > 8 * 1024 * 1024)
        {
            _window = new byte[InitialWindowCapacity];
        }
    }

    private void EnsureWindowCapacityLocked(int requiredLength)
    {
        if (requiredLength <= _window.Length)
        {
            return;
        }

        int newCap = Math.Max(_window.Length * 2, requiredLength);
        Array.Resize(ref _window, newCap);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            lock (_lock)
            {
                _window = Array.Empty<byte>();
                _windowLength = 0;
            }
        }

        base.Dispose(disposing);
    }

    private static void ValidateBufferArgs(byte[] buffer, int offset, int count)
    {
        ArgumentNullException.ThrowIfNull(buffer);
        ArgumentOutOfRangeException.ThrowIfNegative(offset);
        ArgumentOutOfRangeException.ThrowIfNegative(count);
        if (offset + count > buffer.Length)
        {
            throw new ArgumentException("El rango excede el tamaño del búfer.");
        }
    }
}
