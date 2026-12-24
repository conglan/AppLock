using System.Runtime.InteropServices;
using System.Text;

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

    [DllImport("kernel32.dll", EntryPoint = "QueryFullProcessImageNameW",
        CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool QueryFullProcessImageName(
        IntPtr processHandle, uint flags, StringBuilder imageName, ref uint size);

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

    /// <summary>获取进程映像路径；主模块读取失败时可用此 API 兜底。</summary>
    public static string? GetImagePath(IntPtr processHandle)
    {
        try
        {
            var imageName = new StringBuilder(32768);
            uint size = (uint)imageName.Capacity;
            return QueryFullProcessImageName(processHandle, 0, imageName, ref size)
                ? imageName.ToString()
                : null;
        }
        catch
        {
            return null;
        }
    }
}
