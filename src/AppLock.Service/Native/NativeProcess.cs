using System.Runtime.InteropServices;

namespace AppLock.Service.Native;

/// <summary>进程相关的原生调用。</summary>
internal static class NativeProcess
{
    [StructLayout(LayoutKind.Sequential)]
    private struct PROCESS_BASIC_INFORMATION
    {
        public IntPtr Reserved1;
        public IntPtr PebBaseAddress;
        public IntPtr Reserved2_0;
        public IntPtr Reserved2_1;
        public IntPtr UniqueProcessId;
        public IntPtr InheritedFromUniqueProcessId;
    }

    [DllImport("ntdll.dll")]
    private static extern int NtQueryInformationProcess(
        IntPtr processHandle, int processInformationClass,
        ref PROCESS_BASIC_INFORMATION processInformation,
        int processInformationLength, out int returnLength);

    /// <summary>获取父进程 PID，失败返回 -1。</summary>
    public static int GetParentProcessId(IntPtr processHandle)
    {
        try
        {
            var pbi = new PROCESS_BASIC_INFORMATION();
            int status = NtQueryInformationProcess(
                processHandle, 0, ref pbi, Marshal.SizeOf(pbi), out _);
            return status == 0 ? pbi.InheritedFromUniqueProcessId.ToInt32() : -1;
        }
        catch
        {
            return -1;
        }
    }
}
