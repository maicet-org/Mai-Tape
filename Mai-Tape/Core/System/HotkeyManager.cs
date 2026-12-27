using System.Runtime.InteropServices;
using System.Windows.Interop;
using MaiTape.Core.Config;

namespace MaiTape.Core.System;

public sealed class HotkeyManager : IDisposable
{
    private readonly HwndSource _messageSource;
    private readonly Dictionary<int, HotkeyAction> _registeredIds = new();
    private bool _isSuspended;
    private bool _disposed;

    public event EventHandler<HotkeyAction>? HotkeyPressed;

    public HotkeyManager()
    {
        var parameters = new HwndSourceParameters("MaiTape_HotkeySink")
        {
            ParentWindow = NativeMethods.HWND_MESSAGE,
            Width = 0,
            Height = 0,
            WindowStyle = 0
        };

        _messageSource = new HwndSource(parameters);
        _messageSource.AddHook(WndProc);
    }

    public IReadOnlyDictionary<HotkeyAction, string?> ApplyBindings(HotkeySettings settings)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        _isSuspended = false;
        UnregisterAll();

        var seenBindings = new HashSet<HotkeyBinding>();
        var results = new Dictionary<HotkeyAction, string?>();
        foreach (HotkeyAction action in Enum.GetValues<HotkeyAction>())
        {
            HotkeyBinding binding = settings.GetBinding(action);
            if (binding.IsEmpty)
            {
                results[action] = null;
                continue;
            }

            if (!seenBindings.Add(binding))
            {
                results[action] = "Atajo repetido en otra acción";
                continue;
            }

            int id = (int)action + 100;
            uint modifiers = (uint)binding.Modifiers | NativeMethods.MOD_NOREPEAT;
            bool ok = NativeMethods.RegisterHotKey(_messageSource.Handle, id, modifiers, binding.VirtualKey);
            if (ok)
            {
                _registeredIds[id] = action;
                results[action] = null;
            }
            else
            {
                int err = Marshal.GetLastWin32Error();
                results[action] = err == 1409
                    ? "Atajo ocupado por otra aplicación"
                    : $"No se pudo registrar el atajo (código {err})";
            }
        }

        return results;
    }

    public void Suspend()
    {
        if (_disposed || _isSuspended)
        {
            return;
        }

        _isSuspended = true;
        UnregisterAll();
    }

    public void UnregisterAll()
    {
        if (_messageSource.Handle == 0)
        {
            _registeredIds.Clear();
            return;
        }

        foreach (int id in _registeredIds.Keys)
        {
            _ = NativeMethods.UnregisterHotKey(_messageSource.Handle, id);
        }

        _registeredIds.Clear();
    }

    private nint WndProc(nint hwnd, int msg, nint wParam, nint lParam, ref bool handled)
    {
        if (msg == NativeMethods.WM_HOTKEY && !_isSuspended)
        {
            int id = wParam.ToInt32();
            if (_registeredIds.TryGetValue(id, out HotkeyAction action))
            {
                handled = true;
                HotkeyPressed?.Invoke(this, action);
            }
        }

        return 0;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        UnregisterAll();
        _messageSource.RemoveHook(WndProc);
        _messageSource.Dispose();
    }
}
