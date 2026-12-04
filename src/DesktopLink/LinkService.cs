using System;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Runtime.Serialization;
using System.Security.AccessControl;
using System.Security.Principal;
using System.ServiceProcess;
using System.Text;
using System.Threading;
using Microsoft.Win32;

[assembly: System.Reflection.AssemblyTitle("JAF Desktop Link")]
[assembly: System.Reflection.AssemblyVersion("0.1.0.0")]
[assembly: System.Reflection.AssemblyFileVersion("0.1.0.0")]
namespace JAF.DesktopLink
{
    [DataContract]
    internal sealed class Owner
    {
        [DataMember]
        public string Sid;
        [DataMember]
        public string Path;
        [DataMember]
        public string Target;
        [DataMember]
        public string Identity;
        [DataMember]
        public int Pid;
        [DataMember]
        public long Started;
    }

    internal sealed class LinkService : ServiceBase
    {
        private volatile bool stopping;
        private NamedPipeServerStream current;
        private Thread worker;
        private Timer sweep;
        private readonly object gate = new object();
        private const string Ledger = LinkClient.Ledger;
        private string RecordedPath(string sid)
        {
            lock (gate)
            {
                using (var ledger = Registry.LocalMachine.OpenSubKey(Ledger))
                {
                    string saved = ledger == null ? null : ledger.GetValue(sid) as string;
                    return saved == null ? null : LinkClient.Decode<Owner>(saved).Path;
                }
            }
        }

        public LinkService()
        {
            ServiceName = LinkClient.Service;
            CanStop = true;
            AutoLog = false;
        }

        protected override void OnStart(string[] args)
        {
            worker = new Thread(Serve)
            {
                IsBackground = true
            };
            worker.Start();
            sweep = new Timer(delegate
            {
                Sweep();
            }, null, 1000, 1000);
        }

        protected override void OnStop()
        {
            stopping = true;
            if (sweep != null)
            {
                sweep.Dispose();
            }

            if (current != null)
            {
                current.Dispose();
            }

            if (worker != null)
            {
                worker.Join(6000);
            }

            lock (gate)
            {
                using (var ledger = Registry.LocalMachine.OpenSubKey(Ledger, true))
                {
                    if (ledger == null)
                    {
                        return;
                    }

                    foreach (string sid in ledger.GetValueNames())
                    {
                        try
                        {
                            Owner owner = LinkClient.Decode<Owner>((string)ledger.GetValue(sid));
                            if (LinkFiles.RemoveOwned(owner.Path, owner.Target, owner.Identity))
                            {
                                ledger.DeleteValue(sid, false);
                            }
                        }
                        catch (Exception error)
                        {
                            EventLog.WriteEntry("Desktop link left intact: " + error.Message, EventLogEntryType.Warning);
                        }
                    }
                }
            }
        }

        private void Sweep()
        {
            if (stopping)
            {
                return;
            }

            lock (gate)
            {
                try
                {
                    using (var key = Registry.LocalMachine.OpenSubKey(Ledger, true))
                    {
                        if (key == null)
                        {
                            return;
                        }

                        foreach (string sid in key.GetValueNames())
                        {
                            Owner owner = LinkClient.Decode<Owner>((string)key.GetValue(sid));
                            bool alive = false;
                            try
                            {
                                using (var process = Process.GetProcessById(owner.Pid))
                                {
                                    alive = !process.HasExited && process.StartTime.ToUniversalTime().Ticks == owner.Started;
                                }
                            }
                            catch (ArgumentException)
                            {
                            }

                            if (!alive && LinkFiles.RemoveOwned(owner.Path, owner.Target, owner.Identity))
                            {
                                key.DeleteValue(sid, false);
                            }
                        }
                    }
                }
                catch (Exception error)
                {
                    EventLog.WriteEntry(error.Message, EventLogEntryType.Warning);
                }
            }
        }

        private void Serve()
        {
            while (!stopping)
            {
                try
                {
                    var acl = new PipeSecurity();
                    acl.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.NetworkSid, null), PipeAccessRights.FullControl, AccessControlType.Deny));
                    acl.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null), PipeAccessRights.FullControl, AccessControlType.Allow));
                    acl.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null), PipeAccessRights.ReadWrite, AccessControlType.Allow));
                    using (var pipe = new NamedPipeServerStream(LinkClient.Pipe, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous, 4096, 4096, acl))
                    {
                        current = pipe;
                        pipe.WaitForConnection();
                        pipe.ReadMode = PipeTransmissionMode.Byte;
                        using (var reader = new StreamReader(pipe, Encoding.UTF8, false, 4096, true))
                        {
                            using (var writer = new StreamWriter(pipe, new UTF8Encoding(false), 4096, true))
                            {
                                writer.AutoFlush = true;
                                Reply reply;
                                try
                                {
                                    var request = System.Threading.Tasks.Task.Factory.StartNew(delegate
                                    {
                                        var text = new StringBuilder();
                                        while (text.Length <= 256)
                                        {
                                            int character = reader.Read();
                                            if (character < 0 || character == '\n')
                                            {
                                                return text.ToString().TrimEnd('\r');
                                            }

                                            text.Append((char)character);
                                        }

                                        throw new IOException("Link request is too long.");
                                    });
                                    if (!request.Wait(5000))
                                    {
                                        throw new IOException("Link request timed out.");
                                    }

                                    string command = request.Result;
                                    if (command == null || command.Length > 256)
                                    {
                                        throw new IOException("Invalid link request.");
                                    }

                                    string requestedPath = null;
                                    int separator = command.IndexOf('\t');
                                    if (separator >= 0)
                                    {
                                        requestedPath = command.Substring(separator + 1);
                                        command = command.Substring(0, separator);
                                        if (command != "create")
                                        {
                                            throw new IOException("Only create accepts a path.");
                                        }
                                    }

                                    if (command != "create" && command != "remove" && command != "status")
                                    {
                                        throw new IOException("Unknown link operation.");
                                    }

                                    uint processId;
                                    if (!LinkFiles.GetNamedPipeClientProcessId(pipe.SafePipeHandle, out processId))
                                    {
                                        throw new IOException("Cannot identify local client.");
                                    }

                                    string expected = System.IO.Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "JAF.exe");
                                    if (!String.Equals(LinkFiles.ProcessPath((int)processId), expected, StringComparison.OrdinalIgnoreCase))
                                    {
                                        throw new IOException("Only this installed application's controller can request Desktop links.");
                                    }

                                    string sid = null;
                                    string desktop = null;
                                    string local = null;
                                    string path = null;
                                    IDisposable paths = null;
                                    try
                                    {
                                        pipe.RunAsClient(delegate
                                        {
                                            using (var user = WindowsIdentity.GetCurrent())
                                            {
                                                sid = user.User.Value;
                                                if (sid == "S-1-5-18")
                                                {
                                                    throw new IOException("A signed-in user is required.");
                                                }

                                                desktop = LinkFiles.KnownFolder(new Guid("B4BFCC3A-DB2C-424C-B029-7FE99A87C641"), user.Token);
                                                local = LinkFiles.KnownFolder(new Guid("F1B32785-6FBA-4FCF-9D55-7B8E7F157091"), user.Token);
                                                path = command == "create" ? (requestedPath ?? System.IO.Path.Combine(desktop, LinkClient.DefaultFileName)) : (RecordedPath(sid) ?? System.IO.Path.Combine(desktop, LinkClient.DefaultFileName));
                                                path = LinkClient.ValidatePublicPath(path);
                                                string directory = System.IO.Path.GetDirectoryName(path);
                                                string data = System.IO.Path.Combine(local, LinkClient.DataFolder);
                                                if (command == "create" && path.StartsWith(data + "\\", StringComparison.OrdinalIgnoreCase))
                                                {
                                                    throw new IOException("Choose a folder outside JAF's data directory.");
                                                }

                                                paths = command == "create" ? LinkFiles.LockAncestors(directory, data) : LinkFiles.LockAncestors(directory);
                                                if (command == "create")
                                                {
                                                    LinkFiles.VerifyStoryTarget(local, System.IO.Path.GetFileName(path));
                                                }

                                                string probe = System.IO.Path.Combine(directory, ".jaf-access-" + Guid.NewGuid().ToString("N"));
                                                using (var stream = new FileStream(probe, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1, FileOptions.DeleteOnClose))
                                                {
                                                }
                                            }
                                        });
                                        reply = Operation(command, sid, path, local, (int)processId);
                                    }
                                    finally
                                    {
                                        if (paths != null)
                                        {
                                            paths.Dispose();
                                        }
                                    }
                                }
                                catch (Exception error)
                                {
                                    reply = new Reply
                                    {
                                        Ok = false,
                                        Message = error.GetBaseException().Message
                                    };
                                }

                                writer.WriteLine(LinkClient.Encode(reply));
                            }
                        }
                    }
                }
                catch (ObjectDisposedException)
                {
                    if (stopping)
                    {
                        break;
                    }
                }
                catch (IOException)
                {
                    if (stopping)
                    {
                        break;
                    }
                }
                catch (Exception error)
                {
                    EventLog.WriteEntry(error.Message, EventLogEntryType.Error);
                    Thread.Sleep(250);
                }
            }
        }

        private Reply Operation(string command, string sid, string path, string local, int processId)
        {
            lock (gate)
            {
                string target = System.IO.Path.Combine(local, LinkClient.DataFolder, "mount", System.IO.Path.GetFileName(path));
                if (path.StartsWith(@"\\") || local.StartsWith(@"\\"))
                {
                    throw new IOException("Choose a local file path and local AppData.");
                }

                using (var ledger = Registry.LocalMachine.CreateSubKey(Ledger))
                {
                    string saved = ledger.GetValue(sid) as string;
                    Owner owner = saved == null ? null : LinkClient.Decode<Owner>(saved);
                    if (owner != null && command != "create")
                    {
                        path = owner.Path;
                        target = owner.Target;
                    }

                    if (owner != null && (!String.Equals(owner.Path, path, StringComparison.OrdinalIgnoreCase) || !String.Equals(owner.Target, target, StringComparison.OrdinalIgnoreCase)))
                    {
                        throw new IOException("Desktop location changed. The existing owned link was left untouched; remove it through its original account before retrying.");
                    }

                    if (command == "remove")
                    {
                        if (owner != null && owner.Pid != processId)
                        {
                            throw new IOException("Another controller owns this Desktop entry; it was left untouched.");
                        }

                        if (owner != null && !LinkFiles.RemoveOwned(path, target, owner.Identity))
                        {
                            throw new IOException("The Desktop entry was replaced. Its contents were left untouched.");
                        }

                        ledger.DeleteValue(sid, false);
                        return new Reply
                        {
                            Ok = true,
                            Path = path,
                            Target = target
                        };
                    }

                    if (command != "create" && command != "status")
                    {
                        throw new IOException("Unknown link operation.");
                    }

                    using (var link = LinkFiles.OpenLink(path, false))
                    {
                        if (!link.IsInvalid)
                        {
                            string identity = LinkFiles.FileIdentity(link);
                            if (owner == null || identity != owner.Identity || !String.Equals(LinkFiles.ReadLinkTarget(link), target, StringComparison.OrdinalIgnoreCase))
                            {
                                throw new IOException("The Desktop entry " + System.IO.Path.GetFileName(path) + " already exists and is not the current app-owned link. It was left untouched.");
                            }

                            if (owner.Pid != processId)
                            {
                                throw new IOException("The previous Desktop controller is still cleaning up, or another Windows session owns this link. Retry shortly.");
                            }

                            return new Reply
                            {
                                Ok = true,
                                Path = path,
                                Target = target,
                                Identity = identity
                            };
                        }

                        int error = Marshal.GetLastWin32Error();
                        if (error != 2 && error != 3)
                        {
                            throw new IOException("Cannot inspect the Desktop destination.");
                        }
                    }

                    if (command == "status")
                    {
                        return new Reply
                        {
                            Ok = true,
                            Path = path,
                            Target = target
                        };
                    }

                    if (!LinkFiles.CreateSymbolicLink(path, target, 0))
                    {
                        throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error(), "Unable to create the Desktop file link.");
                    }

                    using (var link = LinkFiles.OpenLink(path, false))
                    {
                        if (link.IsInvalid || !String.Equals(LinkFiles.ReadLinkTarget(link), target, StringComparison.OrdinalIgnoreCase))
                        {
                            throw new IOException("The newly created Desktop link could not be verified.");
                        }

                        using (var process = Process.GetProcessById(processId))
                        {
                            owner = new Owner
                            {
                                Sid = sid,
                                Path = path,
                                Target = target,
                                Identity = LinkFiles.FileIdentity(link),
                                Pid = processId,
                                Started = process.StartTime.ToUniversalTime().Ticks
                            };
                        }

                        ledger.SetValue(sid, LinkClient.Encode(owner), RegistryValueKind.String);
                    }

                    return new Reply
                    {
                        Ok = true,
                        Path = path,
                        Target = target,
                        Identity = owner.Identity
                    };
                }
            }
        }

        private static void Main()
        {
            ServiceBase.Run(new LinkService());
        }
    }
}
