using System;
using System.IO;
using System.IO.Pipes;
using System.Runtime.Serialization;
using System.Runtime.Serialization.Json;
using System.Security.Principal;
using System.Text;

namespace JAF.DesktopLink
{
    [DataContract]
    internal sealed class Reply
    {
        [DataMember]
        public bool Ok = false;
        [DataMember]
        public string Message = "";
        [DataMember]
        public string Path = "";
        [DataMember]
        public string Target = "";
        [DataMember]
        public string Identity = "";
    }

    internal static class LinkClient
    {
        public const string Name = "JAF";
        public const string Pipe = Name + ".DesktopLink.v1";
        public const string LauncherPipe = Name + ".Launcher.";
        public const string LauncherMutex = "Local\\" + Name + "Launcher_";
        public const string DataFolder = Name;
        public const string OwnerId = Name + ".Desktop.v1";
        public const string Marker = ".jaf-owned-v1";
        public const string ControlMarker = ".jaf-control-v1";
        public const string StoryMarker = ".jaf-story-v1";
        public const string StoryOwner = Name + ".Story.v1";
        public const string InstallMarker = ".jaf-install-v1";
        public const string Service = Name + "DesktopLink";
        public const string Ledger = @"SOFTWARE\" + Name + @"\DesktopLinksV1";
        public const string DefaultFileName = "hello.txt";
        public static string ValidatePublicPath(string path)
        {
            if (String.IsNullOrWhiteSpace(path) || path.Length > 240 || path.Length < 4 || !Char.IsLetter(path[0]) || path[1] != ':' || path[2] != '\\' || path.IndexOfAny(new[] { '\r', '\n', '\t' }) >= 0)
            {
                throw new IOException("Choose a full local file path.");
            }

            string full = System.IO.Path.GetFullPath(path);
            ValidateFileName(System.IO.Path.GetFileName(full));
            string parent = System.IO.Path.GetDirectoryName(full);
            if (!Directory.Exists(parent))
            {
                throw new IOException("The file's folder does not exist.");
            }

            return full;
        }

        public static string ValidateFileName(string name)
        {
            if (String.IsNullOrEmpty(name) || name.Length > 80 || !System.Text.RegularExpressions.Regex.IsMatch(name, @"\A[A-Za-z0-9][A-Za-z0-9 _.-]*\z") || name.EndsWith(".") || name.EndsWith(" "))
            {
                throw new IOException("Use 1–80 letters, digits, spaces, dots, hyphens or underscores, starting with a letter or digit and ending without a dot or space. Enter a filename, not a path.");
            }

            string stem = name.Split('.')[0].TrimEnd(' ').ToUpperInvariant();
            if (stem == "CON" || stem == "PRN" || stem == "AUX" || stem == "NUL" || System.Text.RegularExpressions.Regex.IsMatch(stem, @"\A(COM|LPT)[0-9]\z"))
            {
                throw new IOException("That filename is reserved by Windows. Choose another name.");
            }

            return name;
        }

        public static string Encode<T>(T data)
        {
            using (var memory = new MemoryStream())
            {
                new DataContractJsonSerializer(typeof(T)).WriteObject(memory, data);
                return Encoding.UTF8.GetString(memory.ToArray());
            }
        }

        public static T Decode<T>(string text)
        {
            using (var memory = new MemoryStream(Encoding.UTF8.GetBytes(text)))
            {
                return (T)new DataContractJsonSerializer(typeof(T)).ReadObject(memory);
            }
        }

        public static Reply Send(string operation, string fileName = null, string directory = null)
        {
            if (operation == "create")
            {
                operation += "\t" + ValidatePublicPath(System.IO.Path.Combine(directory ?? LinkFiles.KnownFolder(new Guid("B4BFCC3A-DB2C-424C-B029-7FE99A87C641"), IntPtr.Zero), ValidateFileName(fileName ?? DefaultFileName)));
            }

            using (var pipe = new NamedPipeClientStream(".", Pipe, PipeDirection.InOut, PipeOptions.None, TokenImpersonationLevel.Impersonation))
            {
                try
                {
                    pipe.Connect(5000);
                }
                catch (TimeoutException)
                {
                    throw new IOException("The Desktop link service is unavailable. Run setup's Repair option; Developer Mode is not required.");
                }

                uint processId;
                if (!LinkFiles.GetNamedPipeServerProcessId(pipe.SafePipeHandle, out processId))
                {
                    throw new IOException("Cannot verify the Desktop link service.");
                }

                LinkFiles.VerifyBrokerServer(processId);
                using (var reader = new StreamReader(pipe, Encoding.UTF8, false, 4096, true))
                {
                    using (var writer = new StreamWriter(pipe, new UTF8Encoding(false), 4096, true))
                    {
                        writer.AutoFlush = true;
                        writer.WriteLine(operation);
                        string line = reader.ReadLine();
                        if (line == null || line.Length > 16384)
                        {
                            throw new IOException("Invalid link service response.");
                        }

                        Reply reply = Decode<Reply>(line);
                        if (!reply.Ok)
                        {
                            throw new IOException(reply.Message);
                        }

                        return reply;
                    }
                }
            }
        }
    }
}
