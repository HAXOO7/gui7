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
            @"Currentuser\Software\Microsoft\Windows\CurrentVersion\Run";
        private const string ValueName = "鬼7";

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
            }
            catch (Exception error)
            {
                OrbitSession.Log("Auto-start toggle: " + error.Message);
                throw;
            }
        }
    }
}
