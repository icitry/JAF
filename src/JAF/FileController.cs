using System;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Threading;

namespace JAF
{
    internal sealed class FileController : IDisposable
    {
        private readonly object gate = new object();
        private readonly AppStore store;
        private readonly string runtimeOverride;
        private readonly string hostPath;
        internal string DataRoot
        {
            get
            {
                return store.Root;
            }
        }

        internal AppStore Storage
        {
            get
            {
                return store;
            }
        }

        private Process host;
        private IntPtr job;
        private Session session;
        private Status state = new Status();
        public readonly Settings Settings;
        public FileController(AppStore storage, string runtime)
        {
            store = storage;
            runtimeOverride = runtime;
            hostPath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "JafFs.exe");
            store.Initialize();
            Settings = store.Load<Settings>("experience-settings.json") ?? new Settings();
            if (Settings.NamingVersion < 2 && (Settings.FileName == null || Settings.FileName == "hello.file"))
            {
                Settings.FileName = JAF.DesktopLink.LinkClient.DefaultFileName;
            }

            Settings.FileName = JAF.DesktopLink.LinkClient.ValidateFileName(Settings.FileName ?? JAF.DesktopLink.LinkClient.DefaultFileName);
            Settings.NamingVersion = 2;
            Session old = store.Load<Session>("session.json");
            if (old != null && old.AppId == AppStore.AppId && old.State == "running")
            {
                state.Message = "The previous session ended. Start to mount the file again; existing folders will be left untouched.";
            }
        }

        public Status Snapshot()
        {
            lock (gate)
            {
                return JsonCodec.Read<Status>(JsonCodec.Write(state));
            }
        }

        public string DesktopFileName
        {
            get
            {
                lock (gate)
                {
                    return Settings.FileName;
                }
            }
        }

        public string PublicFilePath
        {
            get
            {
                lock (gate)
                {
                    return Path.Combine(String.IsNullOrEmpty(Settings.Directory) ? WindowsApi.Desktop() : Settings.Directory, Settings.FileName);
                }
            }
        }

        public void SetDesktopFileName(string name)
        {
            SetPublicFilePath(Path.Combine(Path.GetDirectoryName(PublicFilePath), JAF.DesktopLink.LinkClient.ValidateFileName(name)));
        }

        public void SetPublicFilePath(string path)
        {
            lock (gate)
            {
                if (state.Busy || (host != null && !host.HasExited))
                {
                    throw new IOException("Stop the file before changing its path.");
                }

                path = JAF.DesktopLink.LinkClient.ValidatePublicPath(path);
                var updated = new Settings
                {
                    FileName = Path.GetFileName(path),
                    Directory = Path.GetDirectoryName(path),
                    NamingVersion = 2
                };
                store.Save("experience-settings.json", updated);
                Settings.FileName = updated.FileName;
                Settings.Directory = updated.Directory;
                Settings.NamingVersion = 2;
                state.Message = "Saved.";
            }
        }

        public bool Begin(string command)
        {
            lock (gate)
            {
                if (state.Busy)
                {
                    return false;
                }

                state.Busy = true;
                state.LastCommand = command;
                return true;
            }
        }

        public void End()
        {
            lock (gate)
            {
                state.Busy = false;
            }
        }

        public void Error(Exception error)
        {
            lock (gate)
            {
                state.Phase = "error";
                state.Message = error.Message;
            }
        }

        public void Start()
        {
            lock (gate)
            {
                if (host != null && !host.HasExited)
                {
                    throw new InvalidOperationException("The filesystem is already running.");
                }

                state.Phase = "starting";
                state.Message = "Checking WinFsp and preparing a safe mount…";
            }

            if (host != null)
            {
                host.Dispose();
                host = null;
            }

            if (job != IntPtr.Zero)
            {
                WindowsApi.CloseHandle(job);
                job = IntPtr.Zero;
            }

            RuntimeStatus runtime = RuntimeChecks.Check(runtimeOverride);
            if (!runtime.Compatible)
            {
                throw new InvalidOperationException(runtime.Message);
            }

            if (!File.Exists(hostPath))
            {
                throw new FileNotFoundException("The filesystem program is missing. Reinstall this application.", hostPath);
            }

            store.Save("experience-settings.json", Settings);
            string logs = Path.Combine(store.Root, "logs");
            AppStore.CheckAncestors(logs);
            Directory.CreateDirectory(logs);
            string log = Path.Combine(logs, "host-" + DateTime.UtcNow.ToString("yyyyMMdd-HHmmss-fff") + "-" + Guid.NewGuid().ToString("N") + ".jsonl");
            string expected = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), JAF.DesktopLink.LinkClient.DataFolder);
            if (!String.Equals(store.Root, expected, StringComparison.OrdinalIgnoreCase))
            {
                throw new IOException("The Desktop file uses the standard per-user data folder.");
            }

            string target = Path.Combine(store.Root, "mount");
            Session previous = store.Load<Session>("session.json");
            if (previous != null && previous.AppId == AppStore.AppId && String.Equals(previous.Mount, target, StringComparison.OrdinalIgnoreCase) && !String.IsNullOrEmpty(previous.DirectoryIdentity) && !String.IsNullOrEmpty(previous.MountTarget))
            {
                JAF.DesktopLink.LinkFiles.RemoveDormantMount(target, previous.DirectoryIdentity, previous.MountTarget);
            }

            try
            {
                var options = PersonalityOptions.Load(store);
                if (options.Enabled)
                {
                    options.Validate();
                }

                PersonalityFiles.WriteMode(store, options);
            }
            catch
            {
                PersonalityFiles.WriteMode(store, new PersonalityOptions());
            }

            string mountArgs = "--mount " + WindowsApi.Quote(target.TrimEnd('\\'));
            string extra = " --name " + WindowsApi.Quote(DesktopFileName) + " --state " + WindowsApi.Quote(Path.Combine(store.Root, "story")) + " --profiles " + WindowsApi.Quote(Path.Combine(store.ControlRoot, "reader-profiles.ini")) + " --public-path " + WindowsApi.Quote(PublicFilePath);
            host = WindowsApi.StartOwned(hostPath, mountArgs + extra + " --log " + WindowsApi.Quote(log), out job);
            session = new Session
            {
                Pid = host.Id,
                StartedUtcTicks = host.StartTime.ToUniversalTime().Ticks,
                Executable = hostPath,
                Log = log,
                State = "starting"
            };
            store.Save("session.json", session);
            string mounted = null;
            string startupError = "";
            DateTime deadline = DateTime.UtcNow.AddSeconds(10);
            while (DateTime.UtcNow < deadline && !host.HasExited && mounted == null)
            {
                if (File.Exists(log))
                {
                    using (var file = new FileStream(log, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                    {
                        using (var reader = new StreamReader(file))
                        {
                            string line;
                            while ((line = reader.ReadLine()) != null)
                            {
                                if (!line.EndsWith("}"))
                                {
                                    continue;
                                }

                                if (line.IndexOf("\"op\":\"mount-error\"", StringComparison.Ordinal) >= 0)
                                {
                                    startupError = JsonCodec.Read<HostEvent>(line).Message;
                                    continue;
                                }

                                if (line.IndexOf("\"op\":\"mounted\"", StringComparison.Ordinal) < 0)
                                {
                                    continue;
                                }

                                HostEvent item = JsonCodec.Read<HostEvent>(line);
                                mounted = Path.GetDirectoryName(item.Path);
                                break;
                            }
                        }
                    }
                }

                if (mounted == null)
                {
                    Thread.Sleep(50);
                }
            }

            if (mounted == null)
            {
                if (!host.HasExited)
                {
                    Stop();
                }

                if (String.IsNullOrEmpty(startupError) && File.Exists(log))
                {
                    foreach (string line in File.ReadAllLines(log))
                    {
                        if (line.Contains("\"op\":\"mount-error\"") && line.EndsWith("}"))
                        {
                            startupError = JsonCodec.Read<HostEvent>(line).Message;
                        }
                    }
                }

                throw new IOException("The filesystem could not start safely. " + startupError + " See the log: " + log);
            }

            session.Mount = target.TrimEnd('\\');
            session.DirectoryIdentity = session.Mount.Length > 2 ? WindowsApi.Identity(session.Mount) : "";
            session.State = "running";
            {
                using (var leaf = JAF.DesktopLink.LinkFiles.OpenLink(session.Mount, false))
                {
                    session.MountTarget = JAF.DesktopLink.LinkFiles.MountTarget(leaf);
                }
            }

            store.Save("session.json", session);
            string actual;
            {
                try
                {
                    actual = JAF.DesktopLink.LinkClient.Send("create", DesktopFileName, Path.GetDirectoryName(PublicFilePath)).Path;
                }
                catch
                {
                    Stop();
                    throw;
                }
            }

            lock (gate)
            {
                state.Phase = "running";
                state.HostPid = host.Id;
                state.Mount = session.Mount;
                state.FilePath = actual;
                state.Log = log;
                state.Message = "Ready.";
            }
        }

        public void Stop()
        {
            string linkWarning = null;
            lock (gate)
            {
                state.Phase = "stopping";
                state.Message = "Stopping the filesystem and releasing its mount…";
            }

            if (host != null && !host.HasExited)
            {
                if (!String.Equals(host.MainModule.FileName, hostPath, StringComparison.OrdinalIgnoreCase) || host.StartTime.ToUniversalTime().Ticks != session.StartedUtcTicks)
                {
                    throw new IOException("Host identity changed; it was left untouched.");
                }

                SignalOwned(host.Id, false);
                if (!host.WaitForExit(1500))
                {
                    SignalOwned(host.Id, true);
                }

                if (!host.WaitForExit(8000))
                {
                    throw new IOException("The host did not stop. Close open viewers and try Stop again. Application files have been left intact.");
                }
            }

            if (job != IntPtr.Zero)
            {
                WindowsApi.CloseHandle(job);
                job = IntPtr.Zero;
            }

            {
                try
                {
                    JAF.DesktopLink.LinkClient.Send("remove");
                }
                catch (Exception error)
                {
                    linkWarning = " Desktop entry left untouched: " + error.Message;
                }
            }

            if (session != null)
            {
                session.State = "stopped";
                store.Save("session.json", session);
            }

            if (host != null)
            {
                host.Dispose();
                host = null;
            }

            lock (gate)
            {
                state.Phase = "stopped";
                state.HostPid = 0;
                state.Message = "Stopped. The virtual file is no longer mounted." + linkWarning;
            }
        }

        private static void SignalOwned(int processId, bool useBreak)
        {
            var start = new ProcessStartInfo(Assembly.GetExecutingAssembly().Location, "--signal-stop " + processId + (useBreak ? " --break" : ""))
            {
                UseShellExecute = false,
                CreateNoWindow = true
            };
            using (var signal = Process.Start(start))
            {
                if (!signal.WaitForExit(3000))
                {
                    throw new IOException("The stop helper timed out.");
                }
            }
        }

        private void StoryCommand(string command, string value = "")
        {
            if (Snapshot().Phase != "running")
            {
                throw new InvalidOperationException("Start the file first.");
            }
            var start = new ProcessStartInfo(hostPath, command + " --state " +
                WindowsApi.Quote(Path.Combine(store.Root, "story")) + value)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            using (var process = Process.Start(start))
            {
                process.StandardOutput.ReadToEnd();
                string error = process.StandardError.ReadToEnd();
                process.WaitForExit();
                if (process.ExitCode != 0)
                {
                    throw new IOException("The story could not be updated: " + error);
                }
            }
        }

        public void Reset()
        {
            StoryCommand("--reset");
            lock (gate)
            {
                state.ResetCount++;
                state.Message = "Reset complete. Reopen the file in a viewer to begin again.";
            }
        }

        public void CheckExit()
        {
            lock (gate)
            {
                if (!state.Busy && state.Phase == "running" && host != null && host.HasExited)
                {
                    state.Phase = "error";
                    state.HostPid = 0;
                    state.Message = "The filesystem exited unexpectedly. Start to recover; existing folders will not be deleted.";
                    if (job != IntPtr.Zero)
                    {
                        WindowsApi.CloseHandle(job);
                        job = IntPtr.Zero;
                    }

                    if (session != null)
                    {
                        session.State = "crashed";
                        store.Save("session.json", session);
                    }
                }
            }
        }

        public void Dispose()
        {
            if (job != IntPtr.Zero)
            {
                WindowsApi.CloseHandle(job);
                job = IntPtr.Zero;
            }

            if (host != null)
            {
                host.Dispose();
            }
        }
    }
}
