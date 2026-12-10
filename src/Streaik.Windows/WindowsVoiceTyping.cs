using System.Runtime.InteropServices;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace Streaik.Windows;

internal static class WindowsVoiceTyping
{
    private const ushort WindowsKey = 0x5B, H = 0x48;

    internal static bool TryStart(TextBox input, nint window)
    {
        if (!input.IsEnabled || input.IsReadOnly) return false;
        var (start, length) = (input.SelectionStart, input.SelectionLength);
        if (!input.Focus(FocusState.Programmatic) || GetForegroundWindow() != window) return false;
        input.Select(start, length);
        Input[] shortcut = [Key(WindowsKey), Key(H), Key(H, release: true), Key(WindowsKey, release: true)];
        var size = Marshal.SizeOf<Input>();
        var sent = SendInput((uint)shortcut.Length, shortcut, size);
        if (sent == shortcut.Length) return true;
        // Release only keys Windows accepted as pressed if the shortcut was interrupted.
        if (sent == 2) SendInput(2, [Key(H, release: true), Key(WindowsKey, release: true)], size);
        else if (sent is 1 or 3) SendInput(1, [Key(WindowsKey, release: true)], size);
        return false;
    }

    private static Input Key(ushort key, bool release = false) => new()
    {
        Type = 1,
        Data = new() { Keyboard = new() { VirtualKey = key, Flags = release ? 2u : 0u } }
    };

    [StructLayout(LayoutKind.Sequential)]
    private struct Input { public uint Type; public InputData Data; }

    [StructLayout(LayoutKind.Explicit)]
    private struct InputData
    {
        [FieldOffset(0)] public KeyboardInput Keyboard;
        // Use the full native INPUT union size, not just its keyboard member.
        [FieldOffset(0)] public MouseInput Mouse;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct KeyboardInput
    {
        public ushort VirtualKey, ScanCode;
        public uint Flags, Time;
        public nuint ExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MouseInput
    {
        public int X, Y;
        public uint MouseData, Flags, Time;
        public nuint ExtraInfo;
    }

    [DllImport("user32.dll")] private static extern nint GetForegroundWindow();
    [DllImport("user32.dll", SetLastError = true)] private static extern uint SendInput(uint count, [In] Input[] inputs, int size);
}
