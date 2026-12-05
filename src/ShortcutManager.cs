using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;

namespace DesktopOrbit
{
    // Reversible desktop shortcuts for "manual" mode: create .lnk files on the
    // desktop (recognizable by prefix) so chosen programs/images appear as real,
    // clickable, orbitable desktop icons. Restore deletes only the ones we made.
    internal static class ShortcutManager
    {
        internal const string Prefix = "轨道_";

        private static object Shell()
        {
            return Activator.CreateInstance(
                Type.GetTypeFromProgID("WScript.Shell", true));
        }

        // Create a desktop shortcut named Prefix + safeName pointing at target.
        internal static string Create(string target, string label)
        {
            string safe = Prefix + Sanitize(label);
            string path = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory),
                safe + ".lnk");
            if (File.Exists(path))
                return path;
            object shell = null;
            object lnk = null;
            try
            {
                shell = Shell();
                lnk = InvokeNoReturn(shell, "CreateShortcut", new object[] { path });
                SetProperty(lnk, "TargetPath", target);
                InvokeNoReturn(lnk, "Save", null);
                return path;
            }
            catch
            {
                return path;
            }
            finally
            {
                ReleaseCom(lnk);
                ReleaseCom(shell);
            }
        }

        private static object InvokeNoReturn(object shell, string member, object[] args)
        {
            if (args == null)
                args = new object[0];
            object[] values = new object[args.Length + 1];
            args.CopyTo(values, 1);
            object result = shell.GetType().InvokeMember(
                member, System.Reflection.BindingFlags.InvokeMethod |
                    System.Reflection.BindingFlags.IgnoreCase, null, shell, values);
            return result;
        }

        private static void InvokeNoReturn(object shell, string setter, object[] extra, object value)
        {
            SetProperty(shell, setter, value);
        }

        private static void SetProperty(object target, string name, object value)
        {
            var prop = target.GetType().GetProperty(
                name,
                System.Reflection.BindingFlags.Public |
                    System.Reflection.BindingFlags.NonPublic |
                    System.Reflection.BindingFlags.Instance);
            if (prop != null)
                prop.SetValue(target, value, null);
        }

        // Remove any Prefix*.lnk we created on the desktop.
        internal static int RemoveAll()
        {
            int removed = 0;
            string dir = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
            foreach (var f in Directory.GetFiles(dir, Prefix + "*.lnk"))
            {
                try
                {
                    File.Delete(f);
                    removed++;
                }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
            return removed;
        }

        private static string Sanitize(string name)
        {
            if (string.IsNullOrEmpty(name))
                name = "图标";
            var invalid = Path.GetInvalidFileNameChars();
            var sb = new System.Text.StringBuilder();
            foreach (char c in name)
                sb.Append(Array.IndexOf(invalid, c) >= 0 ? '_' : c);
            string result = sb.ToString().Trim() ?? "图标";
            if (result.Length > 24)
                result = result.Substring(0, 24);
            return result;
        }

        private static void ReleaseCom(object value)
        {
            if (value != null)
                Marshal.ReleaseComObject(value);
        }
    }
}
