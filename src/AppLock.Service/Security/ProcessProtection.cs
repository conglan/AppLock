using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;

namespace AppLock.Service.Security;

/// <summary>
/// 服务进程自保：给自身进程追加 Deny ACE，拒绝交互式用户（含管理员）终止或挂起它。
///
/// 背景：Windows 不提供「结束进程前先验证密码」的机制，能做的只有两件事——
/// 一是让「结束任务」直接失败（拒绝访问），二是被结束几秒后自动恢复
/// （后者由 SCM 的 failure actions 负责，见 ServiceInstaller）。
///
/// 这里实现前者：任务管理器里结束 AppLock 的服务进程会提示拒绝访问；
/// 想绕过必须使用夺取所有权一类的工具，门槛远高于点两下鼠标。
///
/// 注意：SCM（services.exe，SYSTEM + SeDebugPrivilege）仍可停止服务，
/// 因此卸载、升级、关机重启都不受影响。
/// </summary>
internal static class ProcessProtection
{
    private const uint PROCESS_TERMINATE = 0x0001;
    private const uint PROCESS_SUSPEND_RESUME = 0x0800;
    private const uint PROCESS_READ_CONTROL = 0x00020000;
    private const uint SYNCHRONIZE = 0x00100000;

    private const uint PROCESS_WRITE_DAC = 0x00040000;
    private const int SeKernelObject = 6;
    private const int DaclSecurityInformation = 0x00000004;

    private const int FullControl = unchecked((int)0x1F0FFF);

    /// <summary>
    /// 给当前进程追加 Deny ACE。任何失败都静默忽略，不影响服务正常启动。
    /// </summary>
    public static void Protect()
    {
        IntPtr handle = OpenProcess(PROCESS_WRITE_DAC, false, Environment.ProcessId);
        if (handle == IntPtr.Zero) return;

        try
        {
            var acl = new DiscretionaryAcl(false, false, 4);

            var users = new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null);
            var admins = new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null);
            var system = new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null);

            // Deny 必须先加：ACE 按顺序匹配，Allow 命中后就不会再看后面的 Deny。
            acl.AddAccess(AccessControlType.Deny, users,
                (int)(PROCESS_TERMINATE | PROCESS_SUSPEND_RESUME),
                InheritanceFlags.None, PropagationFlags.None);

            acl.AddAccess(AccessControlType.Allow, system, FullControl,
                InheritanceFlags.None, PropagationFlags.None);
            acl.AddAccess(AccessControlType.Allow, admins, FullControl,
                InheritanceFlags.None, PropagationFlags.None);
            acl.AddAccess(AccessControlType.Allow, users,
                (int)(PROCESS_READ_CONTROL | SYNCHRONIZE),
                InheritanceFlags.None, PropagationFlags.None);

            byte[] buffer = new byte[acl.BinaryLength];
            acl.GetBinaryForm(buffer, 0);

            GCHandle pinned = GCHandle.Alloc(buffer, GCHandleType.Pinned);
            try
            {
                int result = SetSecurityInfo(handle, SeKernelObject, DaclSecurityInformation,
                    IntPtr.Zero, IntPtr.Zero, pinned.AddrOfPinnedObject(), IntPtr.Zero);
                if (result != 0) throw new Win32Exception(result);
            }
            finally
            {
                pinned.Free();
            }
        }
        catch
        {
            // 自保失败不应阻止服务启动
        }
        finally
        {
            CloseHandle(handle);
        }
    }

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern int SetSecurityInfo(
        IntPtr handle, int objectType, int securityInfo,
        IntPtr sidOwner, IntPtr sidGroup, IntPtr dacl, IntPtr sacl);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(uint access, bool inheritHandle, int processId);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr handle);
}
