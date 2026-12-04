using System;
using System.IO;
using System.Runtime.Serialization;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;

namespace JAF
{
    [DataContract]
    internal sealed class PersonalityOptions
    {
        [DataMember]
        public bool Enabled = false;
        [DataMember]
        public bool Speech = true;
        [DataMember]
        public string Server = "http://127.0.0.1:11434/v1";
        [DataMember]
        public string Model = "qwen2.5:0.5b";
        [DataMember]
        public string Token = "";
        public static PersonalityOptions Load(AppStore store)
        {
            return store.Load<PersonalityOptions>("personality.json") ?? new PersonalityOptions();
        }

        public void Validate()
        {
            Uri uri;
            if (!Uri.TryCreate(Server, UriKind.Absolute, out uri) || uri.Scheme != "http" || (uri.Host != "127.0.0.1" && uri.Host != "[::1]" && uri.Host != "::1") || uri.UserInfo.Length != 0 || uri.Query.Length != 0 || uri.Fragment.Length != 0 || (uri.AbsolutePath.TrimEnd('/') != "" && uri.AbsolutePath.TrimEnd('/') != "/v1"))
            {
                throw new IOException("Use a local server, such as http://127.0.0.1:11434/v1.");
            }

            Server = uri.GetLeftPart(UriPartial.Authority) + "/v1";
            if (String.IsNullOrWhiteSpace(Model) || Model.Length > 120 || !Regex.IsMatch(Model, @"\A[a-zA-Z0-9_./:-]+\z") || Model.IndexOf("cloud", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                throw new IOException("Choose a local model name.");
            }
        }

        public void Save(AppStore store)
        {
            if (Enabled)
            {
                Validate();
            }

            Token = Guid.NewGuid().ToString("N");
            store.Save("personality.json", this);
            PersonalityFiles.WriteMode(store, this);
        }
    }

    internal static class PersonalityFiles
    {
        public static string StoryPath(AppStore store)
        {
            return Path.Combine(store.Root, "story");
        }

        public static bool IsOwned(AppStore store)
        {
            string root = StoryPath(store);
            AppStore.CheckAncestors(root);
            return Directory.Exists(root) && Read(Path.Combine(root, DesktopLink.LinkClient.StoryMarker), 128) == DesktopLink.LinkClient.StoryOwner;
        }

        public static string Read(string path, int limit)
        {
            AppStore.CheckAncestors(path);
            if (!File.Exists(path))
            {
                return "";
            }

            if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
            {
                throw new IOException("A personality file is a reparse point.");
            }

            using (var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            {
                if (file.Length > limit)
                {
                    throw new IOException("Personality data is too large.");
                }

                using (var reader = new StreamReader(file, new UTF8Encoding(false, true)))
                {
                    return reader.ReadToEnd();
                }
            }
        }

        public static void WriteAtomic(string path, string text)
        {
            AppStore.CheckAncestors(path);
            if (File.Exists(path) && (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
            {
                throw new IOException("A personality file is a reparse point.");
            }

            string temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                File.WriteAllText(temp, text, new UTF8Encoding(false));
                for (int i = 0; ; i++)
                {
                    try
                    {
                        if (File.Exists(path))
                        {
                            File.Replace(temp, path, null);
                        }
                        else
                        {
                            File.Move(temp, path);
                        }

                        break;
                    }
                    catch (IOException)
                    {
                        if (i >= 4)
                        {
                            throw;
                        }

                        Thread.Sleep(15);
                    }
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

        public static void WriteMode(AppStore store, PersonalityOptions options)
        {
            if (!IsOwned(store))
            {
                return;
            }

            string path = Path.Combine(StoryPath(store), "personality-mode.ini");
            string value = "enabled=" + (options.Enabled ? "1" : "0") + "\ntoken=" + options.Token + "\n";
            if (Read(path, 1024) != value)
            {
                WriteAtomic(path, value);
            }
        }

        public static string EncodeHex(string text)
        {
            return BitConverter.ToString(Encoding.UTF8.GetBytes(text)).Replace("-", "").ToLowerInvariant();
        }

        public static string DecodeHex(string text)
        {
            if (text.Length % 2 != 0)
            {
                throw new IOException("Invalid personality context.");
            }

            var bytes = new byte[text.Length / 2];
            for (int i = 0; i < bytes.Length; i++)
            {
                bytes[i] = Convert.ToByte(text.Substring(i * 2, 2), 16);
            }

            return new UTF8Encoding(false, true).GetString(bytes);
        }

        public static string TrimText(string value, int maximum)
        {
            if (value.Length <= maximum)
            {
                return value;
            }

            int end = maximum;
            if (Char.IsHighSurrogate(value[end - 1]))
            {
                end--;
            }

            return value.Substring(0, end);
        }
    }
}
