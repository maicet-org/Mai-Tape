using System.Buffers.Binary;
using System.IO;
using Vortice.MediaFoundation;

namespace MaiTape.Core.Encoding;

internal sealed record ReplayRemuxResult(
    bool Success,
    double DurationSeconds,
    long FileSizeBytes,
    string? ErrorMessage);

internal static unsafe class ReplayMp4Remuxer
{
    public static ReplayRemuxResult RemuxToFile(
        ReplayBufferSnapshot snapshot,
        int requestedDurationSeconds,
        string outputFilePath)
    {
        if (snapshot.InitSegment.Length == 0 || snapshot.Fragments.Count == 0)
        {
            return new ReplayRemuxResult(false, 0, 0, "Todavía no hay suficientes datos en el búfer para guardar un clip.");
        }

        string? directory = Path.GetDirectoryName(outputFilePath);
        if (!string.IsNullOrWhiteSpace(directory))
        {
            Directory.CreateDirectory(directory);
        }

        var segments = new List<StreamSegment>(1 + snapshot.Fragments.Count * 2)
        {
            new(snapshot.InitSegment, 0, snapshot.InitSegment.Length)
        };

        long currentOffset = snapshot.InitSegment.Length;
        foreach (ReplayFragment fragment in snapshot.Fragments)
        {
            long delta = currentOffset - fragment.StreamOffset;
            AppendRebasedFragmentSegments(fragment.Data, delta, segments);
            currentOffset += fragment.Data.Length;
        }

        bool mfStarted = false;
        var collectedSamples = new List<CollectedSample>(1024);

        try
        {
            MediaFactory.MFStartup(true).CheckError();
            mfStarted = true;

            using var compositeStream = new CompositeReadOnlyStream(segments);
            using var inputByteStream = new MFByteStream(compositeStream, disposeStream: false);
            using (IMFAttributes? byteStreamAttrs = inputByteStream.QueryInterfaceOrNull<IMFAttributes>())
            {
                if (byteStreamAttrs is not null)
                {
                    byteStreamAttrs.Set(ByteStreamAttributeKeys.ContentType, "video/mp4");
                    byteStreamAttrs.Set(ByteStreamAttributeKeys.OriginName, "replay.mp4");
                }
            }

            using IMFSourceReader reader = MediaFactory.MFCreateSourceReaderFromByteStream(inputByteStream, null!);

            int srcVideoIndex = -1;
            int srcAudioIndex = -1;
            IMFMediaType? nativeVideoType = null;
            IMFMediaType? nativeAudioType = null;

            try
            {
                DiscoverNativeStreams(reader, out srcVideoIndex, out nativeVideoType, out srcAudioIndex, out nativeAudioType);

                if (srcVideoIndex < 0 || nativeVideoType is null)
                {
                    return new ReplayRemuxResult(false, 0, 0, "No se detectó flujo de video válido en el búfer.");
                }

                reader.SetStreamSelection((int)SourceReaderIndex.AllStreams, false);
                reader.SetStreamSelection(srcVideoIndex, true);
                if (srcAudioIndex >= 0 && nativeAudioType is not null)
                {
                    reader.SetStreamSelection(srcAudioIndex, true);
                }

                ReadAllCompressedSamples(reader, srcVideoIndex, srcAudioIndex, collectedSamples);

                if (!TrySelectWindowStart(
                        collectedSamples,
                        requestedDurationSeconds,
                        out int startVideoIndex,
                        out long idrPtsHns,
                        out long baseTimestampHns))
                {
                    return new ReplayRemuxResult(false, 0, 0, "No se encontró un fotograma clave válido en el búfer.");
                }

                using IMFAttributes writerAttrs = MediaFactory.MFCreateAttributes(2);
                writerAttrs.Set(SinkWriterAttributeKeys.ReadwriteEnableHardwareTransforms, 0u);
                writerAttrs.Set(SinkWriterAttributeKeys.DisableThrottling, 1u);

                using IMFSinkWriter writer = MediaFactory.MFCreateSinkWriterFromURL(outputFilePath, null!, writerAttrs);
                int dstVideoIndex = writer.AddStream(nativeVideoType);
                writer.SetInputMediaType(dstVideoIndex, nativeVideoType, null!);

                int dstAudioIndex = -1;
                if (nativeAudioType is not null)
                {
                    dstAudioIndex = writer.AddStream(nativeAudioType);
                    writer.SetInputMediaType(dstAudioIndex, nativeAudioType, null!);
                }

                writer.BeginWriting();

                long maxEndHns = 0;
                int writtenVideoCount = 0;

                for (int i = 0; i < collectedSamples.Count; i++)
                {
                    CollectedSample entry = collectedSamples[i];
                    if (entry.IsVideo)
                    {
                        if (i < startVideoIndex || entry.TimestampHns < idrPtsHns)
                        {
                            continue;
                        }

                        entry.Sample.Set(SampleAttributeKeys.CleanPoint, entry.IsKeyFrame ? 1u : 0u);
                    }
                    else if (entry.TimestampHns < baseTimestampHns)
                    {
                        continue;
                    }

                    long rebasedTime = Math.Max(0L, entry.TimestampHns - baseTimestampHns);
                    long duration = Math.Max(0L, entry.Sample.SampleDuration);
                    entry.Sample.SampleTime = rebasedTime;

                    RebaseDecodeTimestamp(entry.Sample, baseTimestampHns);

                    if (entry.IsVideo)
                    {
                        writer.WriteSample(dstVideoIndex, entry.Sample);
                        writtenVideoCount++;
                    }
                    else if (dstAudioIndex >= 0)
                    {
                        writer.WriteSample(dstAudioIndex, entry.Sample);
                    }

                    long endHns = rebasedTime + duration;
                    if (endHns > maxEndHns)
                    {
                        maxEndHns = endHns;
                    }
                }

                if (writtenVideoCount == 0)
                {
                    TryDeleteFile(outputFilePath);
                    return new ReplayRemuxResult(false, 0, 0, "No se encontraron fotogramas de video suficientes para guardar el clip.");
                }

                writer.Finalize();

                if (!File.Exists(outputFilePath))
                {
                    return new ReplayRemuxResult(false, 0, 0, "No se generó el archivo MP4 del clip.");
                }

                long fileSize = new FileInfo(outputFilePath).Length;
                if (fileSize <= 0)
                {
                    TryDeleteFile(outputFilePath);
                    return new ReplayRemuxResult(false, 0, 0, "El archivo MP4 generado quedó vacío.");
                }

                double durationSeconds = Math.Max(0.1, maxEndHns / (double)ReplayBuffer.HnsPerSecond);
                return new ReplayRemuxResult(true, durationSeconds, fileSize, null);
            }
            finally
            {
                nativeVideoType?.Dispose();
                nativeAudioType?.Dispose();
            }
        }
        catch (Exception ex)
        {
            TryDeleteFile(outputFilePath);
            return new ReplayRemuxResult(false, 0, 0, $"No se pudo guardar el clip instantáneo: {ex.Message}");
        }
        finally
        {
            foreach (CollectedSample entry in collectedSamples)
            {
                try { entry.Sample.Dispose(); } catch { }
            }

            if (mfStarted)
            {
                try { MediaFactory.MFShutdown(); } catch { }
            }
        }
    }

    private static void DiscoverNativeStreams(
        IMFSourceReader reader,
        out int srcVideoIndex,
        out IMFMediaType? nativeVideoType,
        out int srcAudioIndex,
        out IMFMediaType? nativeAudioType)
    {
        srcVideoIndex = -1;
        nativeVideoType = null;
        srcAudioIndex = -1;
        nativeAudioType = null;

        for (int index = 0; index < 16; index++)
        {
            IMFMediaType? mediaType = null;
            try
            {
                mediaType = reader.GetNativeMediaType(index, 0);
            }
            catch
            {
                break;
            }

            if (mediaType is null)
            {
                break;
            }

            Guid majorType = mediaType.GetGUID(MediaTypeAttributeKeys.MajorType);
            if (majorType == MediaTypeGuids.Video && srcVideoIndex < 0)
            {
                srcVideoIndex = index;
                nativeVideoType = mediaType;
            }
            else if (majorType == MediaTypeGuids.Audio && srcAudioIndex < 0)
            {
                srcAudioIndex = index;
                nativeAudioType = mediaType;
            }
            else
            {
                mediaType.Dispose();
            }
        }
    }

    private static void ReadAllCompressedSamples(
        IMFSourceReader reader,
        int srcVideoIndex,
        int srcAudioIndex,
        List<CollectedSample> destination)
    {
        while (true)
        {
            IMFSample? sample = reader.ReadSample(
                (int)SourceReaderIndex.AnyStream,
                SourceReaderControlFlag.None,
                out int streamIndex,
                out SourceReaderFlag flags,
                out long timestamp);

            if ((flags & SourceReaderFlag.Error) != 0)
            {
                sample?.Dispose();
                throw new InvalidOperationException("Error al leer muestras del búfer de video.");
            }

            if ((flags & SourceReaderFlag.EndOfStream) != 0)
            {
                sample?.Dispose();
                break;
            }

            if (sample is null)
            {
                continue;
            }

            if (streamIndex != srcVideoIndex && streamIndex != srcAudioIndex)
            {
                sample.Dispose();
                continue;
            }

            bool isVideo = streamIndex == srcVideoIndex;
            long sampleTime = sample.SampleTime;
            if (sampleTime < 0 && timestamp >= 0)
            {
                sampleTime = timestamp;
            }

            bool isKeyFrame = false;
            if (isVideo)
            {
                try
                {
                    isKeyFrame = ContainsIdrNalUnit(sample);
                }
                catch
                {
                    if (sample.GetUInt32(SampleAttributeKeys.CleanPoint, out uint cleanPoint).Success)
                    {
                        isKeyFrame = cleanPoint != 0;
                    }
                }
            }

            bool hasDts = false;
            long dtsHns = 0;
            if (sample.GetUInt64(SampleAttributeKeys.DecodeTimestamp, out ulong rawDts).Success)
            {
                hasDts = true;
                dtsHns = unchecked((long)rawDts);
            }

            destination.Add(new CollectedSample(sample, isVideo, isKeyFrame, sampleTime, hasDts, dtsHns));
        }
    }

    private static bool ContainsIdrNalUnit(IMFSample sample)
    {
        using IMFMediaBuffer buffer = sample.ConvertToContiguousBuffer();
        buffer.Lock(out nint ptr, out _, out int currentLength);
        try
        {
            if (ptr == 0 || currentLength <= 4)
            {
                return false;
            }

            ReadOnlySpan<byte> data = new((void*)ptr, currentLength);

            // Paso A: AVCC con prefijo de longitud de 4 bytes big-endian.
            int pos = 0;
            bool avccValid = true;
            bool foundIdr = false;
            while (pos + 4 <= data.Length)
            {
                uint nalLen = BinaryPrimitives.ReadUInt32BigEndian(data.Slice(pos, 4));
                if (nalLen == 0 || nalLen > (uint)(data.Length - pos - 4))
                {
                    avccValid = false;
                    break;
                }

                if ((data[pos + 4] & 0x1F) == 5)
                {
                    foundIdr = true;
                }

                pos += 4 + (int)nalLen;
            }

            if (avccValid && pos == data.Length)
            {
                return foundIdr;
            }

            // Paso B: Annex-B con códigos de inicio 00 00 01 o 00 00 00 01.
            int i = 0;
            while (i + 3 < data.Length)
            {
                if (data[i] == 0 && data[i + 1] == 0)
                {
                    int nalStart = -1;
                    if (data[i + 2] == 1)
                    {
                        nalStart = i + 3;
                    }
                    else if (i + 4 < data.Length && data[i + 2] == 0 && data[i + 3] == 1)
                    {
                        nalStart = i + 4;
                    }

                    if (nalStart >= 0 && nalStart < data.Length)
                    {
                        if ((data[nalStart] & 0x1F) == 5)
                        {
                            return true;
                        }

                        i = nalStart + 1;
                        continue;
                    }
                }

                i++;
            }

            return false;
        }
        finally
        {
            buffer.Unlock();
        }
    }

    private static bool TrySelectWindowStart(
        List<CollectedSample> samples,
        int requestedDurationSeconds,
        out int startVideoIndex,
        out long idrPtsHns,
        out long baseTimestampHns)
    {
        long maxVideoTime = long.MinValue;
        int firstKeyFrameIndex = -1;
        int firstVideoIndex = -1;

        for (int i = 0; i < samples.Count; i++)
        {
            CollectedSample entry = samples[i];
            if (!entry.IsVideo)
            {
                continue;
            }

            if (firstVideoIndex < 0)
            {
                firstVideoIndex = i;
            }

            if (entry.TimestampHns > maxVideoTime)
            {
                maxVideoTime = entry.TimestampHns;
            }

            if (entry.IsKeyFrame && firstKeyFrameIndex < 0)
            {
                firstKeyFrameIndex = i;
            }
        }

        if (firstVideoIndex < 0 || maxVideoTime == long.MinValue)
        {
            startVideoIndex = 0;
            idrPtsHns = 0;
            baseTimestampHns = 0;
            return false;
        }

        int chosenIndex;
        if (firstKeyFrameIndex < 0)
        {
            chosenIndex = firstVideoIndex;
        }
        else
        {
            long requestedHns = Math.Clamp(requestedDurationSeconds, 10, 180) * ReplayBuffer.HnsPerSecond;
            long targetStartHns = maxVideoTime - requestedHns;

            // Elegimos el keyframe IDR más cercano al inicio de la ventana de N segundos (sin recortar por debajo de N).
            chosenIndex = firstKeyFrameIndex;
            for (int i = firstKeyFrameIndex; i < samples.Count; i++)
            {
                CollectedSample entry = samples[i];
                if (entry.IsVideo && entry.IsKeyFrame && entry.TimestampHns <= targetStartHns)
                {
                    chosenIndex = i;
                }
            }
        }

        CollectedSample chosen = samples[chosenIndex];
        startVideoIndex = chosenIndex;
        idrPtsHns = chosen.TimestampHns;
        baseTimestampHns = chosen.HasDecodeTimestamp && chosen.DecodeTimestampHns < idrPtsHns
            ? chosen.DecodeTimestampHns
            : idrPtsHns;
        return true;
    }

    private static void RebaseDecodeTimestamp(IMFSample sample, long baseTimestampHns)
    {
        if (!sample.GetUInt64(SampleAttributeKeys.DecodeTimestamp, out ulong rawDts).Success)
        {
            return;
        }

        long signedDts = unchecked((long)rawDts);
        long rebased = signedDts - baseTimestampHns;
        sample.Set(SampleAttributeKeys.DecodeTimestamp, (ulong)(rebased < 0 ? 0L : rebased));
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch
        {
            // Ignorar si no se puede limpiar el archivo temporal.
        }
    }

    private static void AppendRebasedFragmentSegments(
        byte[] fragmentData,
        long offsetDelta,
        List<StreamSegment> destination)
    {
        if (offsetDelta == 0)
        {
            destination.Add(new StreamSegment(fragmentData, 0, fragmentData.Length));
            return;
        }

        if (!TryFindMoofBounds(fragmentData, out int moofStart, out int moofLength))
        {
            destination.Add(new StreamSegment(fragmentData, 0, fragmentData.Length));
            return;
        }

        int prefixLength = moofStart + moofLength;
        byte[] patchedPrefix = new byte[prefixLength];
        Buffer.BlockCopy(fragmentData, 0, patchedPrefix, 0, prefixLength);

        RebaseMoofBaseDataOffsets(patchedPrefix.AsSpan(moofStart, moofLength), offsetDelta);

        destination.Add(new StreamSegment(patchedPrefix, 0, prefixLength));
        if (prefixLength < fragmentData.Length)
        {
            destination.Add(new StreamSegment(fragmentData, prefixLength, fragmentData.Length - prefixLength));
        }
    }

    private static bool TryFindMoofBounds(ReadOnlySpan<byte> data, out int moofStart, out int moofLength)
    {
        const uint moofFourCc = 0x6D6F6F66; // "moof"
        int pos = 0;

        while (pos + 8 <= data.Length)
        {
            uint size32 = BinaryPrimitives.ReadUInt32BigEndian(data.Slice(pos, 4));
            uint fourCc = BinaryPrimitives.ReadUInt32BigEndian(data.Slice(pos + 4, 4));

            int boxSize;
            if (size32 == 1)
            {
                if (pos + 16 > data.Length) break;
                ulong size64 = BinaryPrimitives.ReadUInt64BigEndian(data.Slice(pos + 8, 8));
                if (size64 < 16 || size64 > (ulong)(data.Length - pos)) break;
                boxSize = (int)size64;
            }
            else
            {
                if (size32 < 8 || size32 > (uint)(data.Length - pos)) break;
                boxSize = (int)size32;
            }

            if (fourCc == moofFourCc)
            {
                moofStart = pos;
                moofLength = boxSize;
                return true;
            }

            pos += boxSize;
        }

        moofStart = 0;
        moofLength = 0;
        return false;
    }

    private static void RebaseMoofBaseDataOffsets(Span<byte> moofBox, long offsetDelta)
    {
        const uint trafFourCc = 0x74726166; // "traf"
        const uint tfhdFourCc = 0x74666864; // "tfhd"

        if (moofBox.Length < 8)
        {
            return;
        }

        int pos = 8;
        while (pos + 8 <= moofBox.Length)
        {
            uint size32 = BinaryPrimitives.ReadUInt32BigEndian(moofBox.Slice(pos, 4));
            uint fourCc = BinaryPrimitives.ReadUInt32BigEndian(moofBox.Slice(pos + 4, 4));
            if (size32 < 8 || pos + size32 > (uint)moofBox.Length)
            {
                break;
            }

            int boxSize = (int)size32;
            if (fourCc == trafFourCc)
            {
                Span<byte> traf = moofBox.Slice(pos + 8, boxSize - 8);
                int tPos = 0;
                while (tPos + 8 <= traf.Length)
                {
                    uint tSize32 = BinaryPrimitives.ReadUInt32BigEndian(traf.Slice(tPos, 4));
                    uint tFourCc = BinaryPrimitives.ReadUInt32BigEndian(traf.Slice(tPos + 4, 4));
                    if (tSize32 < 8 || tPos + tSize32 > (uint)traf.Length)
                    {
                        break;
                    }

                    int tSize = (int)tSize32;
                    if (tFourCc == tfhdFourCc && tSize >= 24)
                    {
                        uint flags = BinaryPrimitives.ReadUInt32BigEndian(traf.Slice(tPos + 8, 4)) & 0x00FFFFFF;
                        if ((flags & 0x000001) != 0)
                        {
                            ulong oldOffset = BinaryPrimitives.ReadUInt64BigEndian(traf.Slice(tPos + 16, 8));
                            long newOffset = unchecked((long)oldOffset) + offsetDelta;
                            if (newOffset >= 0)
                            {
                                BinaryPrimitives.WriteUInt64BigEndian(traf.Slice(tPos + 16, 8), (ulong)newOffset);
                            }
                        }
                    }

                    tPos += tSize;
                }
            }

            pos += boxSize;
        }
    }

    private readonly record struct StreamSegment(byte[] Buffer, int Offset, int Length);

    private readonly record struct CollectedSample(
        IMFSample Sample,
        bool IsVideo,
        bool IsKeyFrame,
        long TimestampHns,
        bool HasDecodeTimestamp,
        long DecodeTimestampHns);

    private sealed class CompositeReadOnlyStream : Stream
    {
        private readonly IReadOnlyList<StreamSegment> _segments;
        private readonly long[] _prefixOffsets;
        private readonly long _totalLength;
        private long _position;

        public CompositeReadOnlyStream(IReadOnlyList<StreamSegment> segments)
        {
            _segments = segments;
            _prefixOffsets = new long[segments.Count + 1];

            long offset = 0;
            for (int i = 0; i < segments.Count; i++)
            {
                _prefixOffsets[i] = offset;
                offset += segments[i].Length;
            }

            _prefixOffsets[segments.Count] = offset;
            _totalLength = offset;
        }

        public override bool CanRead => true;
        public override bool CanSeek => true;
        public override bool CanWrite => false;
        public override long Length => _totalLength;

        public override long Position
        {
            get => _position;
            set => _position = Math.Clamp(value, 0, _totalLength);
        }

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin)
        {
            long target = origin switch
            {
                SeekOrigin.Begin => offset,
                SeekOrigin.Current => _position + offset,
                SeekOrigin.End => _totalLength + offset,
                _ => throw new ArgumentOutOfRangeException(nameof(origin))
            };

            if (target < 0)
            {
                throw new IOException("Posición inválida.");
            }

            _position = Math.Min(target, _totalLength);
            return _position;
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            ArgumentNullException.ThrowIfNull(buffer);
            ArgumentOutOfRangeException.ThrowIfNegative(offset);
            ArgumentOutOfRangeException.ThrowIfNegative(count);
            if (offset + count > buffer.Length)
            {
                throw new ArgumentException("El rango excede el búfer destino.");
            }

            if (count == 0 || _position >= _totalLength)
            {
                return 0;
            }

            int totalRead = 0;
            int segIndex = FindSegmentIndex(_position);

            while (totalRead < count && segIndex < _segments.Count)
            {
                StreamSegment segment = _segments[segIndex];
                long segStart = _prefixOffsets[segIndex];
                int inSegOffset = (int)(_position - segStart);
                int avail = segment.Length - inSegOffset;

                if (avail <= 0)
                {
                    segIndex++;
                    continue;
                }

                int toCopy = Math.Min(count - totalRead, avail);
                Buffer.BlockCopy(segment.Buffer, segment.Offset + inSegOffset, buffer, offset + totalRead, toCopy);

                _position += toCopy;
                totalRead += toCopy;

                if (inSegOffset + toCopy >= segment.Length)
                {
                    segIndex++;
                }
            }

            return totalRead;
        }

        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        private int FindSegmentIndex(long position)
        {
            int lo = 0;
            int hi = _segments.Count - 1;

            while (lo <= hi)
            {
                int mid = lo + ((hi - lo) >> 1);
                long start = _prefixOffsets[mid];
                long end = _prefixOffsets[mid + 1];

                if (position < start)
                {
                    hi = mid - 1;
                }
                else if (position >= end)
                {
                    lo = mid + 1;
                }
                else
                {
                    return mid;
                }
            }

            return _segments.Count;
        }
    }
}
