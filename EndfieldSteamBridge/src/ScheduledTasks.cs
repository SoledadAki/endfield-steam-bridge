using System;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Principal;

namespace EndfieldSteamBridge
{
    // Use the Windows API directly: no schtasks parsing, temporary XML file,
    // or loss of the actual HRESULT behind a generic process exit code.
    internal static class ScheduledTasks
    {
        internal static void Register(string name, string xml)
        {
            WithFolder(name, "创建", delegate(object folder) {
                object task = Call(folder, "RegisterTask", name, xml, 6,
                    WindowsIdentity.GetCurrent().User.Value, null, 3, null);
                Release(task);
            });
        }
        internal static void Delete(string name)
        {
            WithFolder(name, "删除", delegate(object folder) {
                try { Call(folder, "DeleteTask", name, 0); }
                catch (Exception error) {
                    uint code = unchecked((uint)Unwrap(error).HResult);
                    if (code != 0x80070002 && code != 0x80070003) throw;
                }
            });
        }
        internal static void Run(string name)
        {
            WithFolder(name, "运行", delegate(object folder) {
                object task = null, running = null;
                try { task = Call(folder, "GetTask", name); running = Call(task, "Run", new object[] { null }); }
                finally { Release(running); Release(task); }
            });
        }
        private static object Call(object target, string method, params object[] args)
        { return target.GetType().InvokeMember(method, BindingFlags.InvokeMethod, null, target, args); }
        private static void WithFolder(string name, string operation, Action<object> action)
        {
            object service = null, folder = null;
            try {
                service = Activator.CreateInstance(Type.GetTypeFromProgID("Schedule.Service", true));
                Call(service, "Connect", null, null, null, null);
                folder = Call(service, "GetFolder", "\\");
                action(folder);
            }
            catch (Exception error) {
                Exception cause = Unwrap(error);
                throw App.WithHint(new InvalidOperationException(Describe(operation, cause), cause), TaskHint(cause));
            }
            finally { Release(folder); Release(service); }
        }
        private static Exception Unwrap(Exception error)
        {
            while (error is TargetInvocationException && error.InnerException != null) error = error.InnerException;
            return error;
        }
        private static void Release(object value)
        { if (value != null && Marshal.IsComObject(value)) Marshal.FinalReleaseComObject(value); }
        internal static string TaskHint(Exception error)
        {
            switch (unchecked((uint)error.HResult)) {
                case 0x80070005: return "请以管理员身份运行本工具。";
                case 0x80041315: case 0x80070422: case 0x800706BA:
                    return "请启用 Windows 的“任务计划程序”服务后重试。";
                case 0x80041310: case 0x80070534: return "请用安装 Steam 的 Windows 账号登录。";
                case 0x80040154: return "Windows 任务计划程序缺失，请修复系统组件。";
                default: return "无法完成操作，请以管理员身份重新运行本工具。";
            }
        }
        internal static string Describe(string operation, Exception error)
        {
            uint code = unchecked((uint)error.HResult);
            return "无法" + operation + "辅助启动任务。\n\n错误码：0x" + code.ToString("X8") +
                "\n系统信息：" + error.Message.Trim() + "\n\n" + TaskHint(error) + "\n版本：" + App.Version;
        }
    }
}
