using System.Runtime.InteropServices;

namespace AppLock.Service;

/// <summary>检测当前控制台会话是否已锁定（Win+L）。</summary>
internal static class SessionLockDetector
{
    [DllImport("wtsapi32.dll", SetLastError = true)]
    private static extern bool WTSQuerySessionInformation(
        IntPtr hServer, int sessionId, int wtsInfoClass, out IntPtr ppBuffer, out uint pBytesReturned);

    [DllImport("wtsapi32.dll")]
    private static extern void WTSFreeMemory(IntPtr memory);

    [DllImport("kernel32.dll")]
    private static extern int WTSGetActiveConsoleSessionId();

    private const int WTSSessionInfoEx = 25;
    private const int WTS_SESSIONSTATE_LOCK = 1;

    public static bool IsSessionLocked()
    {
        int sessionId = WTSGetActiveConsoleSessionId();
        if (sessionId == unchecked((int)0xFFFFFFFF)) return false;

        IntPtr buffer = IntPtr.Zero;
        try
        {
            if (!WTSQuerySessionInformation(IntPtr.Zero, sessionId, WTSSessionInfoEx, out buffer, out uint bytesReturned))
                return false;

            // WTSINFOEX 中 SessionFlags 的偏移：64 位为 16，32 位为 12
            int offset = IntPtr.Size == 8 ? 16 : 12;
            if (bytesReturned < offset + 4) return false;

            int flags = Marshal.ReadInt32(buffer, offset);
            return flags == WTS_SESSIONSTATE_LOCK;
        }
        catch
        {
            return false;
        }
        finally
        {
            if (buffer != IntPtr.Zero) WTSFreeMemory(buffer);
        }
    }
}
