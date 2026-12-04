using System;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.IO.Pipes;
using System.Runtime.Serialization;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using JAF.DesktopLink;
using Microsoft.Win32;

namespace JAF
{
    [DataContract]
    internal sealed class ReaderEvent
    {
        [DataMember(Name = "op")]
        public string Operation = "";
        [DataMember(Name = "image")]
        public string Image = "";
    }

    internal sealed class TrayContext : ApplicationContext, IDisposable
    {
        private readonly FileController controller;
        private readonly string pipeName;
        private readonly Control dispatch = new Control();
        private readonly NotifyIcon tray = new NotifyIcon();
        private readonly System.Windows.Forms.Timer timer = new System.Windows.Forms.Timer();
        private NamedPipeServerStream server;
        private volatile bool stopped;
        private volatile bool workingSave;
        private SettingsForm settings;
        private bool closing;
        private FileSystemWatcher watcher;
        private DateTime replacementDue = DateTime.MaxValue;
        private string publishedIdentity;
        private readonly PersonalityProcess personality;
        public TrayContext(FileController owner, string pipe, bool automatic, bool showSettings)
        {
            controller = owner;
            pipeName = pipe;
            personality = new PersonalityProcess(owner.Storage);
            IntPtr handle = dispatch.Handle;
            LegacyData.MigrateStartup();
            var menu = new ContextMenuStrip();
            menu.Items.Add("Settings", null, delegate
            {
                ShowSettings();
            });
            menu.Items.Add("Reset story", null, delegate
            {
                Dispatch("reset");
            });
            menu.Items.Add("Exit", null, delegate
            {
                Dispatch("shutdown");
            });
            tray.Text = "JAF";
            tray.Icon = SystemIcons.Application;
            tray.ContextMenuStrip = menu;
            tray.Visible = true;
            tray.DoubleClick += delegate
            {
                ShowSettings();
            };
            new Thread(Serve)
            {
                IsBackground = true
            }.Start();
            timer.Interval = 350;
            timer.Tick += delegate
            {
                controller.CheckExit();
                TrackDesktop();
                personality.Tick(controller.Snapshot());
                if (settings != null && !settings.IsDisposed)
                {
                    settings.UpdateState();
                }
            };
            timer.Start();
            if (showSettings)
            {
                ShowSettings();
            }

            if (automatic)
            {
                dispatch.BeginInvoke(new Action(delegate
                {
                    Dispatch("start");
                }));
            }
        }

        public FileController Owner
        {
            get
            {
                return controller;
            }
        }

        internal LocalOllama LocalServer
        {
            get
            {
                return personality.LocalServer;
            }
        }

        private void ShowSettings()
        {
            if (settings == null || settings.IsDisposed)
            {
                settings = new SettingsForm(this);
            }

            settings.Show();
            if (settings.WindowState == FormWindowState.Minimized)
            {
                settings.WindowState = FormWindowState.Normal;
            }

            settings.Activate();
        }

        public string Dispatch(string command)
        {
            if (command == "status")
            {
                return JsonCodec.Write(controller.Snapshot());
            }

            if (command == "focus" || command == "settings")
            {
                ShowSettings();
                return "ok";
            }

            if (command.StartsWith("set-path ", StringComparison.Ordinal))
            {
                controller.SetPublicFilePath(command.Substring(9));
                return "ok";
            }

            if (command.StartsWith("set-name ", StringComparison.Ordinal))
            {
                controller.SetDesktopFileName(command.Substring(9));
                return "ok";
            }

            if (command == "open-folder")
            {
                Process.Start(new ProcessStartInfo("explorer.exe", WindowsApi.Quote(Path.GetDirectoryName(controller.PublicFilePath))) { UseShellExecute = true, WorkingDirectory = Environment.GetFolderPath(Environment.SpecialFolder.Windows) });
                return "ok";
            }

            if (command == "copy-path")
            {
                Clipboard.SetText(controller.Snapshot().FilePath);
                return "ok";
            }

            if (command == "image" || command == "audio" || command == "video" || command == "inspector")
            {
                return OpenMedia(command);
            }

            if (command == "notepad" || command == "paint")
            {
                var status = controller.Snapshot();
                if (status.Phase != "running")
                {
                    return "not running";
                }

                string executable = command == "notepad" ? Path.Combine(Environment.SystemDirectory, "notepad.exe") : Find("mspaint.exe");
                if (executable == null)
                {
                    return "That application is not installed.";
                }

                Process.Start(new ProcessStartInfo(executable, WindowsApi.Quote(status.FilePath)) { UseShellExecute = true, WorkingDirectory = Environment.GetFolderPath(Environment.SpecialFolder.Windows) });
                return "ok";
            }

            if (command != "start" && command != "stop" && command != "reset" && command != "shutdown")
            {
                return "unknown command";
            }

            if (workingSave)
            {
                return "busy";
            }

            if (!controller.Begin(command))
            {
                return "busy";
            }

            if (command == "shutdown")
            {
                closing = true;
            }

            Task.Factory.StartNew(delegate
            {
                try
                {
                    if (command == "start")
                    {
                        controller.Start();
                    }
                    else if (command == "reset")
                    {
                        controller.Reset();
                    }
                    else
                    {
                        controller.Stop();
                    }
                }
                catch (Exception error)
                {
                    if (command == "start")
                    {
                        try
                        {
                            controller.Stop();
                        }
                        catch
                        {
                        }
                    }

                    controller.Error(error);
                    dispatch.BeginInvoke(new Action(delegate
                    {
                        tray.ShowBalloonTip(7000, "JAF", error.Message, ToolTipIcon.Warning);
                        ShowSettings();
                    }));
                }
                finally
                {
                    controller.End();
                }
            }).ContinueWith(delegate
            {
                if (!stopped)
                {
                    dispatch.BeginInvoke(new Action(delegate
                    {
                        if (closing && controller.Snapshot().HostPid == 0)
                        {
                            stopped = true;
                            ExitThread();
                        }
                    }));
                }
            });
            return "accepted";
        }

        private static string Find(string name)
        {
            foreach (string directory in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(';'))
            {
                try
                {
                    string path = Path.Combine(directory.Trim('"'), name);
                    if (File.Exists(path))
                    {
                        return path;
                    }
                }
                catch (ArgumentException)
                {
                }
            }

            return null;
        }

        private string OpenMedia(string kind)
        {
            var status = controller.Snapshot();
            if (status.Phase != "running")
            {
                return "not running";
            }

            string path = Path.Combine(status.Mount, ".jaf-" + Path.GetFileNameWithoutExtension(controller.DesktopFileName) + (kind == "image" ? ".png" : kind == "audio" ? ".wav" : kind == "inspector" ? ".inspect.txt" : ".mp4"));
            try
            {
                Process.Start(new ProcessStartInfo(path) { UseShellExecute = true, WorkingDirectory = Environment.GetFolderPath(Environment.SpecialFolder.Windows) });
                return "ok";
            }
            catch (Exception error)
            {
                MessageBox.Show(error.Message, "JAF", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return "error: " + error.Message;
            }
        }

        private void TrackDesktop()
        {
            var status = controller.Snapshot();
            if (status.Phase != "running" || status.Busy)
            {
                if (watcher != null)
                {
                    watcher.Dispose();
                    watcher = null;
                }

                publishedIdentity = null;
                return;
            }

            if (watcher != null && !String.Equals(watcher.Filter, Path.GetFileName(status.FilePath), StringComparison.OrdinalIgnoreCase))
            {
                watcher.Dispose();
                watcher = null;
                replacementDue = DateTime.MaxValue;
            }

            if (watcher == null)
            {
                using (var link = LinkFiles.OpenLink(status.FilePath, false))
                {
                    if (link.IsInvalid || LinkFiles.ReadLinkTarget(link) == null)
                    {
                        return;
                    }

                    publishedIdentity = LinkFiles.FileIdentity(link);
                }

                watcher = new FileSystemWatcher(Path.GetDirectoryName(status.FilePath), Path.GetFileName(status.FilePath));
                watcher.NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite | NotifyFilters.Size;
                FileSystemEventHandler change = delegate
                {
                    dispatch.BeginInvoke(new Action(delegate
                    {
                        replacementDue = DateTime.UtcNow.AddMilliseconds(700);
                    }));
                };
                watcher.Changed += change;
                watcher.Created += change;
                watcher.Deleted += change;
                watcher.Renamed += delegate
                {
                    dispatch.BeginInvoke(new Action(delegate
                    {
                        replacementDue = DateTime.UtcNow.AddMilliseconds(700);
                    }));
                };
                watcher.EnableRaisingEvents = true;
            }

            if (!workingSave && DateTime.UtcNow >= replacementDue)
            {
                replacementDue = DateTime.MaxValue;
                workingSave = true;
                Task.Factory.StartNew(delegate
                {
                    try
                    {
                        RecoverReplacement(status);
                    }
                    catch (IOException)
                    {
                        dispatch.BeginInvoke(new Action(delegate
                        {
                            replacementDue = DateTime.UtcNow.AddSeconds(2);
                        }));
                    }
                    catch (Exception error)
                    {
                        dispatch.BeginInvoke(new Action(delegate
                        {
                            tray.ShowBalloonTip(7000, "Saved edit preserved", error.Message, ToolTipIcon.Warning);
                        }));
                    }
                    finally
                    {
                        workingSave = false;
                    }
                });
            }
        }

        private void RecoverReplacement(Status status)
        {
            if (publishedIdentity == null || controller.Snapshot().Phase != "running")
            {
                return;
            }

            string archive = null;
            string error = null;
            using (var file = LinkFiles.CreateFile(status.FilePath, 0x80010080, 0, IntPtr.Zero, 3, 0x00200000, IntPtr.Zero))
            {
                if (file.IsInvalid)
                {
                    return;
                }

                if (LinkFiles.ReadLinkTarget(file) != null)
                {
                    return;
                }

                if (!LinkFiles.IsRegular(file))
                {
                    throw new IOException("A replacement Desktop entry is not a regular file; it was left untouched.");
                }

                using (var input = new FileStream(file, FileAccess.Read))
                {
                    if (input.Length > 32 * 1024 * 1024)
                    {
                        throw new IOException("Saved file is larger than 32 MiB and was left on the Desktop. Move it aside before restarting JAF.");
                    }

                    string folder = Path.Combine(controller.DataRoot, "story", "edits");
                    AppStore.CheckAncestors(folder);
                    Directory.CreateDirectory(folder);
                    archive = Path.Combine(folder, Guid.NewGuid().ToString("N") + ".bin");
                    using (var output = new FileStream(archive, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                    {
                        input.CopyTo(output);
                        output.Flush(true);
                    }

                    var info = new ProcessStartInfo(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "JafFs.exe"), "--import --state " + WindowsApi.Quote(Path.Combine(controller.DataRoot, "story")) + " " + WindowsApi.Quote(archive))
                    {
                        UseShellExecute = false,
                        CreateNoWindow = true,
                        RedirectStandardError = true
                    };
                    using (var import = Process.Start(info))
                    {
                        var errors = import.StandardError.ReadToEndAsync();
                        if (!import.WaitForExit(15000))
                        {
                            import.Kill();
                            import.WaitForExit();
                            throw new IOException("Applying the edit timed out. Its complete original is preserved in Saved Edits; the Desktop file was left intact.");
                        }

                        error = errors.Result;
                        if (import.ExitCode == 0)
                        {
                            error = null;
                        }
                    }

                    LinkFiles.RetireArchived(file);
                }
            }

            var link = LinkClient.Send("create", Path.GetFileName(status.FilePath), Path.GetDirectoryName(status.FilePath));
            publishedIdentity = link.Identity;
            dispatch.BeginInvoke(new Action(delegate
            {
                tray.ShowBalloonTip(5000, error == null ? "The file remembers" : "Saved file preserved", error == null ? "Your saved edit changed the other views. A complete copy is retained in Saved Edits." : "This edit could not be used, but its original bytes are safe in Saved Edits. " + error, error == null ? ToolTipIcon.Info : ToolTipIcon.Warning);
            }));
        }

        private void Serve()
        {
            while (!stopped)
            {
                try
                {
                    var acl = new PipeSecurity();
                    acl.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.NetworkSid, null), PipeAccessRights.FullControl, AccessControlType.Deny));
                    acl.AddAccessRule(new PipeAccessRule(WindowsIdentity.GetCurrent().User, PipeAccessRights.FullControl, AccessControlType.Allow));
                    using (var pipe = new NamedPipeServerStream(pipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous, 4096, 4096, acl))
                    {
                        server = pipe;
                        pipe.WaitForConnection();
                        using (var reader = new StreamReader(pipe, Encoding.UTF8, false, 4096, true))
                        {
                            using (var writer = new StreamWriter(pipe, new UTF8Encoding(false), 4096, true))
                            {
                                writer.AutoFlush = true;
                                string command = reader.ReadLine();
                                if (command == null || command.Length > 512)
                                {
                                    continue;
                                }

                                string response = (string)dispatch.Invoke(new Func<string>(delegate
                                {
                                    try
                                    {
                                        return Dispatch(command);
                                    }
                                    catch (Exception error)
                                    {
                                        return "error: " + error.GetBaseException().Message;
                                    }
                                }));
                                writer.WriteLine(response);
                            }
                        }
                    }
                }
                catch (ObjectDisposedException)
                {
                    break;
                }
                catch (IOException)
                {
                    if (stopped)
                    {
                        break;
                    }
                }
                catch (InvalidOperationException)
                {
                    if (stopped)
                    {
                        break;
                    }
                }
            }
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                stopped = true;
                timer.Stop();
                personality.Dispose();
                if (watcher != null)
                {
                    watcher.Dispose();
                }

                if (server != null)
                {
                    server.Dispose();
                }

                tray.Visible = false;
                tray.Dispose();
                if (settings != null)
                {
                    settings.Dispose();
                }

                dispatch.Dispose();
            }

            base.Dispose(disposing);
        }
    }
}
