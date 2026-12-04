using System;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Reflection;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Win32;

[assembly: AssemblyTitle("JAF")]
[assembly: AssemblyVersion("0.1.0.0")]
[assembly: AssemblyFileVersion("0.1.0.0")]
[assembly: System.Runtime.Versioning.TargetFramework(".NETFramework,Version=v4.8", FrameworkDisplayName = ".NET Framework 4.8")]
namespace JAF
{
    internal static class Program
    {
        public static void PrepareUninstall(string requested, string data, bool upgrading = false)
        {
            string directory = Path.GetFullPath(requested).TrimEnd('\\');
            ValidateInstallRoot(directory);
            string launcher = Path.Combine(directory, "JAF.exe");
            string storyHost = Path.Combine(directory, "JafFs.exe");
            int result = Command(DesktopLink.LinkClient.LauncherPipe + SessionKey(data), "shutdown");
            if (result != 0)
            {
                throw new IOException("Close the launcher and open viewers, then retry uninstall. No files have been removed.");
            }

            DateTime deadline = DateTime.UtcNow.AddSeconds(10);
            while (true)
            {
                bool active = false;
                foreach (string name in new[]
                {
                    "JAF",
                    "JafFs"
                }

                )
                {
                    foreach (Process process in Process.GetProcessesByName(name))
                    {
                        using (process)
                        {
                            if (process.Id == Process.GetCurrentProcess().Id)
                            {
                                continue;
                            }

                            try
                            {
                                string image = process.MainModule.FileName;
                                if (String.Equals(image, launcher, StringComparison.OrdinalIgnoreCase) || String.Equals(image, storyHost, StringComparison.OrdinalIgnoreCase))
                                {
                                    active = true;
                                }
                            }
                            catch (InvalidOperationException)
                            {
                            }
                            catch (System.ComponentModel.Win32Exception)
                            {
                                throw new IOException("An application process in another session could not be checked. Close JAF in other Windows sessions and retry uninstall.");
                            }
                        }
                    }
                }

                if (!active)
                {
                    if (!upgrading)
                    {
                        using (var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run", true))
                        {
                            if (key != null && String.Equals(key.GetValue("JAF") as string, WindowsApi.Quote(launcher), StringComparison.OrdinalIgnoreCase))
                            {
                                key.DeleteValue("JAF", false);
                            }
                        }
                    }

                    return;
                }

                if (DateTime.UtcNow >= deadline)
                {
                    throw new IOException("The installed application is still running in another session. Close it there before uninstalling. It was left untouched.");
                }

                Thread.Sleep(100);
            }
        }

        public static void ValidateInstallRoot(string requested, bool protectedInstallation = false)
        {
            string path = Path.GetFullPath(requested).TrimEnd('\\');
            if (protectedInstallation && !String.Equals(path, Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "JAF"), StringComparison.OrdinalIgnoreCase))
            {
                throw new IOException("The Desktop Link SYSTEM service must be installed in the protected Program Files\\JAF directory. Custom installation paths are not supported.");
            }

            if (path.Length < 4 || path.StartsWith(@"\\") || String.Equals(path, Path.GetPathRoot(path).TrimEnd('\\'), StringComparison.OrdinalIgnoreCase) || String.Equals(path, WindowsApi.Desktop().TrimEnd('\\'), StringComparison.OrdinalIgnoreCase))
            {
                throw new IOException("Choose a dedicated application directory; a drive root or Desktop root is not allowed.");
            }

            AppStore.CheckAncestors(path);
            if (File.Exists(path))
            {
                throw new IOException("The installation path is a file and was left untouched.");
            }

            if (Directory.Exists(path))
            {
                if (!LegacyData.IsInstallRoot(path))
                {
                    throw new IOException("The installation directory already exists without this app's ownership marker. It was left untouched.");
                }
            }
        }

        public static string SessionKey(string root)
        {
            using (var hash = SHA256.Create())
            {
                string text = WindowsIdentity.GetCurrent().User.Value + "|" + Process.GetCurrentProcess().SessionId + "|" + Path.GetFullPath(root).ToUpperInvariant();
                return BitConverter.ToString(hash.ComputeHash(Encoding.UTF8.GetBytes(text))).Replace("-", "").Substring(0, 24);
            }
        }

        public static string Request(string pipe, string command, int timeout)
        {
            using (var client = new NamedPipeClientStream(".", pipe, PipeDirection.InOut, PipeOptions.None))
            {
                client.Connect(timeout);
                using (var reader = new StreamReader(client, Encoding.UTF8, false, 4096, true))
                {
                    using (var writer = new StreamWriter(client, new UTF8Encoding(false), 4096, true))
                    {
                        writer.AutoFlush = true;
                        writer.WriteLine(command);
                        return reader.ReadLine();
                    }
                }
            }
        }

        internal static int Command(string pipe, string command)
        {
            string reply;
            try
            {
                reply = Request(pipe, command, 3000);
            }
            catch (TimeoutException)
            {
                if (command == "shutdown" || command == "stop")
                {
                    return 0;
                }

                Console.Error.WriteLine("The launcher is not running.");
                return 2;
            }

            if (command.StartsWith("set-path ", StringComparison.Ordinal) || command.StartsWith("set-name ", StringComparison.Ordinal) || command == "status" || command == "open-folder" || command == "focus" || command == "copy-path" || command == "notepad" || command == "paint" || command == "image" || command == "audio" || command == "video")
            {
                Console.WriteLine(reply);
                return command == "status" || reply == "ok" ? 0 : 1;
            }

            if (reply != "accepted")
            {
                Console.Error.WriteLine(reply);
                return 3;
            }

            DateTime deadline = DateTime.UtcNow.AddSeconds(20);
            while (DateTime.UtcNow < deadline)
            {
                Thread.Sleep(100);
                try
                {
                    string text = Request(pipe, "status", 500);
                    if (String.IsNullOrEmpty(text) && command == "shutdown")
                    {
                        return 0;
                    }

                    Status status = JsonCodec.Read<Status>(text);
                    if (!status.Busy && status.LastCommand == command)
                    {
                        if (command == "shutdown" && status.Phase != "error")
                        {
                            continue;
                        }

                        Console.WriteLine(JsonCodec.Write(status));
                        return status.Phase == "error" ? 1 : 0;
                    }
                }
                catch (TimeoutException)
                {
                    if (command == "shutdown")
                    {
                        return 0;
                    }
                }
                catch (IOException)
                {
                    if (command == "shutdown")
                    {
                        return 0;
                    }
                }
            }

            Console.Error.WriteLine("The launcher command timed out.");
            return 4;
        }

        [STAThread]
        private static int Main(string[] args)
        {
            string data = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), JAF.DesktopLink.LinkClient.DataFolder);
            string command = null;
            string runtime = null;
            bool automatic = true;
            bool settings = false;
            bool personalityWorker = false;
            try
            {
                for (int i = 0; i < args.Length; i++)
                {
                    if (args[i] == "--data-dir" && i + 1 < args.Length)
                    {
                        data = args[++i];
                    }
                    else if (args[i] == "--runtime-root" && i + 1 < args.Length)
                    {
                        runtime = args[++i];
                    }
                    else if (args[i] == "--command" && i + 1 < args.Length)
                    {
                        command = args[++i];
                    }
                    else if (args[i] == "--no-auto-start")
                    {
                        automatic = false;
                    }
                    else if (args[i] == "--settings")
                    {
                        settings = true;
                    }
                    else if (args[i] == "--personality-worker")
                    {
                        personalityWorker = true;
                    }
                    else if (args[i] == "--validate-install-root" && i + 1 < args.Length)
                    {
                        ValidateInstallRoot(args[++i], true);
                        return 0;
                    }
                    else if (args[i] == "--prepare-uninstall" && i + 1 < args.Length)
                    {
                        int upgrade = Array.IndexOf(args, "--upgrade-code");
                        Guid code;
                        bool upgrading = upgrade >= 0 && upgrade + 1 < args.Length && Guid.TryParse(args[upgrade + 1], out code);
                        PrepareUninstall(args[++i], data, upgrading);
                        return 0;
                    }
                    else if (args[i] == "--signal-stop" && i + 1 < args.Length)
                    {
                        int processId = Int32.Parse(args[++i]);
                        using (var process = Process.GetProcessById(processId))
                        {
                            string image = process.MainModule.FileName;
                            if (!String.Equals(image, Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "JafFs.exe"), StringComparison.OrdinalIgnoreCase))
                            {
                                return 5;
                            }
                        }

                        WindowsApi.Signal(processId, Array.IndexOf(args, "--break") >= 0);
                        return 0;
                    }
                    else if (args[i] == "--check-runtime")
                    {
                        Console.WriteLine(JsonCodec.Write(RuntimeChecks.Check(runtime)));
                        return RuntimeChecks.Check(runtime).Compatible ? 0 : 1;
                    }
                    else
                    {
                        throw new ArgumentException("Unknown or incomplete option: " + args[i]);
                    }
                }

                if (personalityWorker)
                {
                    return PersonalityWorker.Run(new AppStore(data));
                }

                string key = SessionKey(data);
                string pipe = DesktopLink.LinkClient.LauncherPipe + key;
                if (command != null)
                {
                    return Command(pipe, command);
                }

                bool created;
                using (var singleton = new Mutex(false, DesktopLink.LinkClient.LauncherMutex + key, out created))
                {
                    if (!created)
                    {
                        try
                        {
                            Request(pipe, "settings", 5000);
                            return 0;
                        }
                        catch (Exception)
                        {
                            Console.Error.WriteLine("The launcher is already starting. Try again shortly.");
                            return 2;
                        }
                    }

                    Application.EnableVisualStyles();
                    Application.SetCompatibleTextRenderingDefault(false);
                    using (FileController controller = new FileController(new AppStore(data), runtime))
                    {
                        using (TrayContext context = new TrayContext(controller, pipe, automatic, settings))
                        {
                            Application.Run(context);
                        }
                    }
                }

                return 0;
            }
            catch (Exception error)
            {
                if (personalityWorker || command != null || Array.IndexOf(args, "--validate-install-root") >= 0 || Array.IndexOf(args, "--prepare-uninstall") >= 0 || Array.IndexOf(args, "--check-runtime") >= 0)
                {
                    Console.Error.WriteLine(error.Message);
                    return 1;
                }

                MessageBox.Show(error.Message, "JAF", MessageBoxButtons.OK, MessageBoxIcon.Error);
                return 1;
            }
        }
    }
}
