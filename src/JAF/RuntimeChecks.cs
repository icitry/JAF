using System;
using System.Diagnostics;
using System.IO;
using Microsoft.Win32;

namespace JAF
{
    internal static class RuntimeChecks
    {
        public static RuntimeStatus Check(string rootOverride)
        {
            string root = rootOverride;
            if (root == null)
            {
                foreach (RegistryView view in new[]
                {
                    RegistryView.Registry32,
                    RegistryView.Registry64
                }

                )
                {
                    using (var hive = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, view))
                    {
                        using (var key = hive.OpenSubKey(@"SOFTWARE\WinFsp"))
                        {
                            if (key != null)
                            {
                                root = key.GetValue("InstallDir") as string;
                                if (!String.IsNullOrEmpty(root))
                                {
                                    break;
                                }
                            }
                        }
                    }
                }
            }

            var result = new RuntimeStatus();
            if (String.IsNullOrEmpty(root))
            {
                return result;
            }

            result.Dll = Path.Combine(root, "bin", "winfsp-x64.dll");
            if (!File.Exists(result.Dll))
            {
                return result;
            }

            var version = FileVersionInfo.GetVersionInfo(result.Dll);
            result.Version = version.FileVersion;
            result.Compatible = version.FileMajorPart == 2 && (version.FileMinorPart > 1 || (version.FileMinorPart == 1 && version.FileBuildPart >= 25156));
            result.Message = result.Compatible ? "WinFsp " + result.Version + " is available." : "This build needs WinFsp 2.x, version 2.1.25156 or later. The installed runtime will not be replaced by the launcher.";
            return result;
        }
    }
}
