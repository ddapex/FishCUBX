using System;
using System.Runtime.InteropServices;
using System.Threading;

namespace CubixFishBot;

public static class Input
{
    [StructLayout(LayoutKind.Sequential)]
    struct MOUSEINPUT
    {
        public int dx;
        public int dy;
        public uint mouseData;
        public uint dwFlags;
        public uint time;
        public IntPtr dwExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct KEYBDINPUT
    {
        public ushort wVk;
        public ushort wScan;
        public uint dwFlags;
        public uint time;
        public IntPtr dwExtraInfo;
    }

    [StructLayout(LayoutKind.Explicit)]
    struct INPUTUNION
    {
        [FieldOffset(0)] public MOUSEINPUT mi;
        [FieldOffset(0)] public KEYBDINPUT ki;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct INPUT
    {
        public uint type;
        public INPUTUNION u;
    }

    [DllImport("user32.dll", SetLastError = true)]
    static extern uint SendInput(uint nInputs, INPUT[] pInputs, int cbSize);
    [DllImport("user32.dll")]
    static extern bool SetCursorPos(int x, int y);
    [DllImport("user32.dll")]
    static extern bool GetCursorPos(out POINT p);
    [DllImport("user32.dll")]
    static extern uint MapVirtualKey(uint uCode, uint uMapType);

    [StructLayout(LayoutKind.Sequential)]
    public struct POINT { public int X, Y; }

    const uint INPUT_MOUSE = 0;
    const uint INPUT_KEYBOARD = 1;
    const uint MOUSEEVENTF_LEFTDOWN = 0x0002;
    const uint MOUSEEVENTF_LEFTUP = 0x0004;
    const uint MOUSEEVENTF_RIGHTDOWN = 0x0008;
    const uint MOUSEEVENTF_RIGHTUP = 0x0010;
    const uint KEYEVENTF_KEYUP = 0x0002;

    static void SendMouse(uint flags)
    {
        INPUT[] arr =
        {
            new INPUT
            {
                type = INPUT_MOUSE,
                u = new INPUTUNION
                {
                    mi = new MOUSEINPUT { dwFlags = flags, dwExtraInfo = IntPtr.Zero }
                }
            }
        };
        SendInput(1, arr, Marshal.SizeOf<INPUT>());
    }

    static void SendKey(ushort vk, bool up)
    {
        ushort scan = (ushort)MapVirtualKey(vk, 0);
        INPUT[] arr =
        {
            new INPUT
            {
                type = INPUT_KEYBOARD,
                u = new INPUTUNION
                {
                    ki = new KEYBDINPUT { wVk = vk, wScan = scan, dwFlags = up ? KEYEVENTF_KEYUP : 0, dwExtraInfo = IntPtr.Zero }
                }
            }
        };
        SendInput(1, arr, Marshal.SizeOf<INPUT>());
    }

    public static void MoveTo(int x, int y) => SetCursorPos(x, y);

    public static POINT CursorPosition()
    {
        GetCursorPos(out POINT p);
        return p;
    }

    public static void LeftDown() => SendMouse(MOUSEEVENTF_LEFTDOWN);
    public static void LeftUp() => SendMouse(MOUSEEVENTF_LEFTUP);
    public static void RightDown() => SendMouse(MOUSEEVENTF_RIGHTDOWN);
    public static void RightUp() => SendMouse(MOUSEEVENTF_RIGHTUP);

    public static void ClickLeft(int holdMs = 18)
    {
        LeftDown();
        Thread.Sleep(holdMs);
        LeftUp();
    }

    public static void ClickRight(int holdMs = 18)
    {
        RightDown();
        Thread.Sleep(holdMs);
        RightUp();
    }

    public const ushort VK_D = 0x44;
    public const ushort VK_A = 0x41;
    public const ushort VK_E = 0x45;
    public const ushort VK_ESCAPE = 0x1B;

    public static void PressKey(ushort vk, int holdMs = 20)
    {
        SendKey(vk, false);
        Thread.Sleep(holdMs);
        SendKey(vk, true);
    }
}
