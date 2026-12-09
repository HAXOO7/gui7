using System;
using Microsoft.Win32;
using System.Windows.Forms;
using System.Linq;

namespace DesktopOrbit
{
    // Per-user auto-start via the classic Run key. Default off; the user
    // explicitly enables it from the control panel. No system-level change.
    internal static class AutoStart
    {
        private const string RunKey =
            @"Software\Microsoft\Windows\CurrentVersion\Run";
        // ASCII value name so the registry key is stable across locales.
        private const string ValueName = "gui7_autostart";

        internal static bool IsEnabled()
        {
            using (var key = Registry.CurrentUser.OpenSubKey(RunKey))
                return key != null && key.GetValue(ValueName) != null;
        }

        internal static void SetEnabled(bool enabled)
        {
            try
            {
                using (var key = Registry.CurrentUser.CreateSubKey(RunKey))
                {
                    if (key == null)
                        throw new InvalidOperationException("无法写入开机自启设置。");
                    if (enabled)
                        key.SetValue(ValueName, "\"" + Application.ExecutablePath + "\"", RegistryValueKind.String);
                    else if (key.GetValueNames().Any(v => String.Equals(v, ValueName)))
                        key.DeleteValue(ValueName, false);
                }
                // Read-back verify: never report success on a silent no-op.
                if (IsEnabled() != enabled)
                    throw new InvalidOperationException("开机自启设置未能写入注册表。");
            }
            catch (Exception error)
            {
                OrbitSession.Log("Auto-start toggle: " + error.Message);
                throw;
            }
        }

        // Remove the old Chinese-named registry value left by pre-v0.07 builds.
        internal static void CleanupLegacy()
        {
            const string legacy = "鬼7";
            using (var key = Registry.CurrentUser.OpenSubKey(RunKey, true))
            {
                if (key != null && key.GetValueNames().Any(v => String.Equals(v, legacy)))
                    key.DeleteValue(legacy, false);
            }
        }
    }
}
