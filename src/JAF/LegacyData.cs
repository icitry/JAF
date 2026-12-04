using System;
using System.Diagnostics;
using System.IO;
using System.Threading;
using Microsoft.Win32;
using JAF.DesktopLink;

namespace JAF
{
    internal static class LegacyData
    {
        private const string Folder = "TheLyingFile";
        private const string Owner = "LiarLiar.Desktop.v1";
        private const string Marker = ".liarliar-owned-v1";

        private static bool Owned(string directory, string marker, string owner)
        {
            return PersonalityFiles.Read(Path.Combine(directory, marker), 128).Trim() == owner;
        }

        public static bool IsInstallRoot(string directory)
        {
            return Owned(directory, LinkClient.InstallMarker, LinkClient.OwnerId) ||
                Owned(directory, ".liarliar-install-v1", Owner);
        }

        private static Session ReadSession(string root, string relative)
        {
            string text = PersonalityFiles.Read(Path.Combine(root, relative), 65536);
            return text.Length == 0 ? null : JsonCodec.Read<Session>(text);
        }

        private static void StopPrevious(string root)
        {
            string key = Program.SessionKey(root);
            Mutex launcher;
            if (Mutex.TryOpenExisting("Local\\LiarLiarLauncher_" + key, out launcher))
            {
                launcher.Dispose();
                if (Program.Command("LiarLiar.Launcher." + key, "shutdown") != 0)
                {
                    throw new IOException("Close the previous JAF session before migrating its data.");
                }
            }

            Session session = ReadSession(root, "control/session.json") ?? ReadSession(root, "session.json");
            if (session == null || session.AppId != Owner)
            {
                return;
            }

            if (session.State == "running" && session.Pid > 0)
            {
                try
                {
                    using (var process = Process.GetProcessById(session.Pid))
                    {
                        if (!process.HasExited && process.StartTime.ToUniversalTime().Ticks == session.StartedUtcTicks &&
                            String.Equals(process.MainModule.FileName, session.Executable, StringComparison.OrdinalIgnoreCase))
                        {
                            throw new IOException("The previous JAF filesystem is still running. Stop it before migrating its data.");
                        }
                    }
                }
                catch (ArgumentException)
                {
                }
            }

            string mount = Path.Combine(root, "mount");
            if (String.Equals(session.Mount, mount, StringComparison.OrdinalIgnoreCase) &&
                !String.IsNullOrEmpty(session.DirectoryIdentity) && !String.IsNullOrEmpty(session.MountTarget))
            {
                LinkFiles.RemoveDormantMount(mount, session.DirectoryIdentity, session.MountTarget);
            }
        }

        private static void CheckTree(string root)
        {
            foreach (string path in Directory.EnumerateFileSystemEntries(root))
            {
                var attributes = File.GetAttributes(path);
                if ((attributes & FileAttributes.ReparsePoint) != 0)
                {
                    throw new IOException("The previous JAF data contains a link or active mount and was left untouched: " + path);
                }

                if ((attributes & FileAttributes.Directory) != 0)
                {
                    CheckTree(path);
                }
            }
        }

        private static bool CheckMarker(string root, string oldMarker, string oldOwner, string marker, string owner)
        {
            if (!Directory.Exists(root))
            {
                return false;
            }

            bool legacy = Owned(root, oldMarker, oldOwner);
            if (!legacy && !Owned(root, marker, owner))
            {
                throw new IOException("The previous JAF data has an invalid ownership marker: " + root);
            }

            string target = Path.Combine(root, marker);
            if (File.Exists(target) && !Owned(root, marker, owner))
            {
                throw new IOException("The new JAF ownership marker conflicts with existing data.");
            }

            return legacy;
        }

        private static void CheckMarkers(string root)
        {
            CheckMarker(root, Marker, Owner, LinkClient.Marker, LinkClient.OwnerId);
            CheckMarker(Path.Combine(root, "control"), ".control-owned-v1", Owner, LinkClient.ControlMarker, LinkClient.OwnerId);
            CheckMarker(Path.Combine(root, "story"), ".story-owned-v1", "LiarLiar.Story.v1", LinkClient.StoryMarker, LinkClient.StoryOwner);
        }

        private static void UpgradeMarker(string root, string oldMarker, string oldOwner, string marker, string owner)
        {
            if (!Directory.Exists(root))
            {
                return;
            }

            bool legacy = CheckMarker(root, oldMarker, oldOwner, marker, owner);
            string target = Path.Combine(root, marker);
            PersonalityFiles.WriteAtomic(target, owner);
            if (legacy)
            {
                File.Delete(Path.Combine(root, oldMarker));
            }
        }

        private static string Rebase(string path, string oldRoot, string root)
        {
            return path != null && path.StartsWith(oldRoot + "\\", StringComparison.OrdinalIgnoreCase)
                ? root + path.Substring(oldRoot.Length) : path;
        }

        private static void UpgradeSession(string root, string oldRoot, string relative)
        {
            Session session = ReadSession(root, relative);
            if (session == null || session.AppId != Owner)
            {
                return;
            }

            session.AppId = LinkClient.OwnerId;
            session.Mount = Rebase(session.Mount, oldRoot, root);
            session.Log = Rebase(session.Log, oldRoot, root);
            session.Executable = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), LinkClient.Name, "JafFs.exe");
            session.Pid = 0;
            session.State = "stopped";
            PersonalityFiles.WriteAtomic(Path.Combine(root, relative), JsonCodec.Write(session));
        }

        public static void Migrate(string root)
        {
            string parent = Path.GetDirectoryName(root);
            string previous = Path.Combine(parent, Folder);
            bool standardName = String.Equals(Path.GetFileName(root), LinkClient.DataFolder, StringComparison.OrdinalIgnoreCase);
            if (!Directory.Exists(root) && standardName && Directory.Exists(previous))
            {
                AppStore.CheckAncestors(previous);
                if (!Owned(previous, Marker, Owner))
                {
                    throw new IOException("The previous data folder is not owned by JAF and was left untouched.");
                }

                StopPrevious(previous);
                CheckTree(previous);
                CheckMarkers(previous);
                if (!String.Equals(Path.GetFullPath(previous), Path.Combine(parent, Folder), StringComparison.OrdinalIgnoreCase) ||
                    !String.Equals(Path.GetFullPath(root), Path.Combine(parent, LinkClient.DataFolder), StringComparison.OrdinalIgnoreCase))
                {
                    throw new IOException("Unexpected JAF data migration paths.");
                }

                Directory.Move(previous, root);
            }

            if (!Directory.Exists(root) || !Owned(root, Marker, Owner))
            {
                return;
            }

            StopPrevious(root);
            CheckTree(root);
            CheckMarkers(root);
            UpgradeMarker(Path.Combine(root, "control"), ".control-owned-v1", Owner, LinkClient.ControlMarker, LinkClient.OwnerId);
            UpgradeMarker(Path.Combine(root, "story"), ".story-owned-v1", "LiarLiar.Story.v1", LinkClient.StoryMarker, LinkClient.StoryOwner);
            string oldRoot = standardName ? previous : root;
            UpgradeSession(root, oldRoot, "control/session.json");
            UpgradeSession(root, oldRoot, "session.json");
            UpgradeMarker(root, Marker, Owner, LinkClient.Marker, LinkClient.OwnerId);
        }

        public static void MigrateStartup()
        {
            string current = System.Reflection.Assembly.GetExecutingAssembly().Location;
            if (!String.Equals(current, Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), LinkClient.Name, "JAF.exe"), StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            using (var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run", true))
            {
                if (key == null)
                {
                    return;
                }

                string old = WindowsApi.Quote(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), @"The Lying File\TheLyingFile.exe"));
                string expected = WindowsApi.Quote(current);
                string existing = key.GetValue(LinkClient.Name) as string;
                if (String.Equals(key.GetValue(Folder) as string, old, StringComparison.OrdinalIgnoreCase) &&
                    (existing == null || String.Equals(existing, expected, StringComparison.OrdinalIgnoreCase)))
                {
                    key.SetValue(LinkClient.Name, expected);
                    key.DeleteValue(Folder, false);
                }
            }
        }
    }
}
