using Microsoft.Win32;
using System;
using System.Diagnostics;
using System.IO;
using System.Security;
using System.Text;

namespace OpenRdpGuard.Services
{
    public interface IAutoStartService
    {
        bool IsAutoStartEnabled();
        (bool Success, string Message) SetAutoStartEnabled(bool enabled);
        string GetAutoStartStatusText();
    }

    public class AutoStartService : IAutoStartService
    {
        private const string TaskName = "OpenRdpGuardAutoStart";
        private const string RunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
        private const string RunValueName = "OpenRdpGuard";
        public const string AutoStartArgument = "--autostart";

        public bool IsAutoStartEnabled()
        {
            return IsScheduledTaskEnabled() || IsRegistryRunEnabled();
        }

        public string GetAutoStartStatusText()
        {
            if (IsScheduledTaskEnabled())
            {
                return "已开启（计划任务 - 管理员权限）";
            }

            if (IsRegistryRunEnabled())
            {
                return "已开启（当前用户登录启动）";
            }

            return "未开启";
        }

        public (bool Success, string Message) SetAutoStartEnabled(bool enabled)
        {
            if (!enabled)
            {
                var taskRemoved = RemoveScheduledTask();
                var regRemoved = RemoveRegistryRun();
                if (IsAutoStartEnabled())
                {
                    return (false, "关闭开机自启动失败，请确认当前具有管理员权限。");
                }

                return (taskRemoved || regRemoved || !IsAutoStartEnabled(), "已关闭随系统自动启动。");
            }

            var exePath = Environment.ProcessPath;
            if (string.IsNullOrWhiteSpace(exePath) || !File.Exists(exePath))
            {
                return (false, "无法获取当前程序路径，无法设置自动启动。");
            }

            if (TryCreateScheduledTask(exePath))
            {
                RemoveRegistryRun();
                return (true, "已开启随系统自动启动（计划任务 - 管理员权限）。");
            }

            if (TrySetRegistryRun(exePath))
            {
                return (true, "已开启随系统自动启动（当前用户登录启动）。");
            }

            return (false, "开启开机自启动失败，请尝试以管理员身份运行后重试。");
        }

        private static bool IsScheduledTaskEnabled()
        {
            try
            {
                var exitCode = RunSchtasks($"/Query /TN \"{TaskName}\"");
                return exitCode == 0;
            }
            catch
            {
                return false;
            }
        }

        private static bool TryCreateScheduledTask(string exePath)
        {
            string? tempXmlPath = null;
            try
            {
                var workingDir = Path.GetDirectoryName(exePath) ?? AppDomain.CurrentDomain.BaseDirectory;
                var escapedExe = SecurityElement.Escape(exePath);
                var escapedDir = SecurityElement.Escape(workingDir);
                var escapedArgs = SecurityElement.Escape(AutoStartArgument);

                var xml = $@"<?xml version=""1.0"" encoding=""UTF-16""?>
<Task version=""1.2"" xmlns=""http://schemas.microsoft.com/windows/2004/02/mit/task"">
  <RegistrationInfo>
    <Description>RdpGuard Auto Start</Description>
  </RegistrationInfo>
  <Triggers>
    <LogonTrigger>
      <Enabled>true</Enabled>
    </LogonTrigger>
  </Triggers>
  <Principals>
    <Principal id=""Author"">
      <LogonType>InteractiveToken</LogonType>
      <RunLevel>HighestAvailable</RunLevel>
    </Principal>
  </Principals>
  <Settings>
    <MultipleInstancesPolicy>IgnoreNew</MultipleInstancesPolicy>
    <DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries>
    <StopIfGoingOnBatteries>false</StopIfGoingOnBatteries>
    <AllowHardTerminate>true</AllowHardTerminate>
    <StartWhenAvailable>true</StartWhenAvailable>
    <RunOnlyIfNetworkAvailable>false</RunOnlyIfNetworkAvailable>
    <IdleSettings>
      <StopOnIdleEnd>false</StopOnIdleEnd>
      <RestartOnIdle>false</RestartOnIdle>
    </IdleSettings>
    <AllowStartOnDemand>true</AllowStartOnDemand>
    <Enabled>true</Enabled>
    <Hidden>false</Hidden>
    <RunOnlyIfIdle>false</RunOnlyIfIdle>
    <WakeToRun>false</WakeToRun>
    <ExecutionTimeLimit>PT0S</ExecutionTimeLimit>
    <Priority>7</Priority>
  </Settings>
  <Actions Context=""Author"">
    <Exec>
      <Command>{escapedExe}</Command>
      <Arguments>{escapedArgs}</Arguments>
      <WorkingDirectory>{escapedDir}</WorkingDirectory>
    </Exec>
  </Actions>
</Task>";

                tempXmlPath = Path.Combine(Path.GetTempPath(), $"OpenRdpGuard_Task_{Guid.NewGuid():N}.xml");
                File.WriteAllText(tempXmlPath, xml, Encoding.Unicode);

                var exitCode = RunSchtasks($"/Create /TN \"{TaskName}\" /XML \"{tempXmlPath}\" /F");
                return exitCode == 0;
            }
            catch
            {
                return false;
            }
            finally
            {
                if (!string.IsNullOrWhiteSpace(tempXmlPath) && File.Exists(tempXmlPath))
                {
                    try { File.Delete(tempXmlPath); } catch { }
                }
            }
        }

        private static bool RemoveScheduledTask()
        {
            try
            {
                if (!IsScheduledTaskEnabled())
                {
                    return true;
                }

                var exitCode = RunSchtasks($"/Delete /TN \"{TaskName}\" /F");
                return exitCode == 0;
            }
            catch
            {
                return false;
            }
        }

        private static int RunSchtasks(string arguments)
        {
            using var process = new Process
            {
                StartInfo = new ProcessStartInfo
                {
                    FileName = "schtasks.exe",
                    Arguments = arguments,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true
                }
            };

            process.Start();
            process.WaitForExit(10000);
            return process.HasExited ? process.ExitCode : -1;
        }

        private static bool IsRegistryRunEnabled()
        {
            try
            {
                using var key = Registry.CurrentUser.OpenSubKey(RunKeyPath, false);
                var value = key?.GetValue(RunValueName) as string;
                return !string.IsNullOrWhiteSpace(value);
            }
            catch
            {
                return false;
            }
        }

        private static bool TrySetRegistryRun(string exePath)
        {
            try
            {
                using var key = Registry.CurrentUser.OpenSubKey(RunKeyPath, true)
                    ?? Registry.CurrentUser.CreateSubKey(RunKeyPath, true);
                key?.SetValue(RunValueName, $"\"{exePath}\" {AutoStartArgument}", RegistryValueKind.String);
                return true;
            }
            catch
            {
                return false;
            }
        }

        private static bool RemoveRegistryRun()
        {
            try
            {
                using var key = Registry.CurrentUser.OpenSubKey(RunKeyPath, true);
                if (key?.GetValue(RunValueName) != null)
                {
                    key.DeleteValue(RunValueName, false);
                }
                return true;
            }
            catch
            {
                return false;
            }
        }
    }
}
