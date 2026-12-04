using System;
using System.IO;
using System.Text;

namespace JAF
{
    internal sealed class AppStore
    {
        public const string AppId = JAF.DesktopLink.LinkClient.OwnerId;
        public readonly string Root;
        public string ControlRoot
        {
            get
            {
                return Path.Combine(Root, "control");
            }
        }

        public string Marker
        {
            get
            {
                return Path.Combine(Root, DesktopLink.LinkClient.Marker);
            }
        }

        public AppStore(string root)
        {
            Root = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar);
        }

        public void Initialize()
        {
            CheckAncestors(Root);
            LegacyData.Migrate(Root);
            if (Directory.Exists(Root) && !File.Exists(Marker))
            {
                throw new IOException("The settings directory already exists without this app's ownership marker. It was left untouched: " + Root);
            }

            if (!Directory.Exists(Root))
            {
                Directory.CreateDirectory(Root);
                File.WriteAllText(Marker, AppId, new UTF8Encoding(false));
            }

            if (File.GetAttributes(Marker).HasFlag(FileAttributes.ReparsePoint) || File.ReadAllText(Marker) != AppId)
            {
                throw new IOException("Invalid settings ownership marker; no existing files were modified.");
            }

            CheckAncestors(ControlRoot);
            string controlMarker = Path.Combine(ControlRoot, DesktopLink.LinkClient.ControlMarker);
            if (Directory.Exists(ControlRoot) && (!File.Exists(controlMarker) || File.GetAttributes(controlMarker).HasFlag(FileAttributes.ReparsePoint) || File.ReadAllText(controlMarker) != AppId))
            {
                throw new IOException("An unowned control directory was left untouched.");
            }

            if (!Directory.Exists(ControlRoot))
            {
                Directory.CreateDirectory(ControlRoot);
                File.WriteAllText(controlMarker, AppId, new UTF8Encoding(false));
            }
        }

        public static void CheckAncestors(string path)
        {
            for (string current = path; !String.IsNullOrEmpty(current); current = Path.GetDirectoryName(current))
            {
                if (Directory.Exists(current) && File.GetAttributes(current).HasFlag(FileAttributes.ReparsePoint))
                {
                    throw new IOException("A settings path contains a reparse point: " + current);
                }

                if (current == Path.GetPathRoot(current))
                {
                    break;
                }
            }
        }

        public T Load<T>(string name)
            where T : class
        {
            string path = Path.Combine(ControlRoot, name);
            if (!File.Exists(path))
            {
                path = Path.Combine(Root, name);
                if (!File.Exists(path))
                {
                    return null;
                }
            }

            if (File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint))
            {
                throw new IOException("A settings file is a reparse point and was left untouched.");
            }

            return JsonCodec.Read<T>(File.ReadAllText(path));
        }

        public void Save<T>(string name, T value)
        {
            string destination = Path.Combine(ControlRoot, name);
            if (File.Exists(destination) && File.GetAttributes(destination).HasFlag(FileAttributes.ReparsePoint))
            {
                throw new IOException("A settings file is a reparse point and was left untouched.");
            }

            string temp = destination + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                using (var file = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    byte[] bytes = Encoding.UTF8.GetBytes(JsonCodec.Write(value));
                    file.Write(bytes, 0, bytes.Length);
                    file.Flush(true);
                }

                if (File.Exists(destination))
                {
                    File.Replace(temp, destination, null);
                }
                else
                {
                    File.Move(temp, destination);
                }
            }
            finally
            {
                if (File.Exists(temp))
                {
                    File.Delete(temp);
                }
            }
        }
    }
}
