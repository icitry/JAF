using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace JAF.DesktopLink
{
    internal static class LinkFiles
    {
        private sealed class AncestorGuard : IDisposable
        {
            private readonly List<SafeFileHandle> handles = new List<SafeFileHandle>();
            public AncestorGuard(string[] directories)
            {
                try
                {
                    foreach (string directory in directories)
                    {
                        string full = System.IO.Path.GetFullPath(directory);
                        if (full.StartsWith(@"\\") || full.Length < 3 || full[1] != ':' || full[2] != '\\')
                        {
                            throw new IOException("Desktop links require local directory paths.");
                        }

                        string current = System.IO.Path.GetPathRoot(full);
                        Lock(current);
                        foreach (string part in full.Substring(current.Length).Split(new[] { '\\' }, StringSplitOptions.RemoveEmptyEntries))
                        {
                            current = System.IO.Path.Combine(current, part);
                            Lock(current);
                        }
                    }
                }
                catch
                {
                    Dispose();
                    throw;
                }
            }

            private void Lock(string path)
            {
                var handle = CreateFile(path, 0x81, 1, IntPtr.Zero, 3, 0x02200000, IntPtr.Zero);
                if (handle.IsInvalid)
                {
                    handle.Dispose();
                    throw new IOException("A Desktop link directory could not be safely locked; existing entries were left untouched.");
                }

                handles.Add(handle);
                Info info;
                if (!GetFileInformationByHandle(handle, out info) || (info.attributes & 0x410) != 0x10)
                {
                    throw new IOException("A Desktop link directory changed or contains a reparse point; existing entries were left untouched.");
                }
            }

            public void Dispose()
            {
                foreach (var handle in handles)
                {
                    handle.Dispose();
                }

                handles.Clear();
            }
        }

        public static IDisposable LockAncestors(params string[] directories)
        {
            return new AncestorGuard(directories);
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct ServiceStatus
        {
            public uint type;
            public uint state;
            public uint controls;
            public uint exit;
            public uint specific;
            public uint checkpoint;
            public uint hint;
            public uint pid;
            public uint flags;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct ServiceConfig
        {
            public uint type;
            public uint start;
            public uint error;
            public IntPtr binary;
            public IntPtr group;
            public uint tag;
            public IntPtr dependencies;
            public IntPtr account;
            public IntPtr display;
        }

        [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr OpenSCManager(string machine, string database, uint access);
        [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr OpenService(IntPtr manager, string name, uint access);
        [DllImport("advapi32.dll", SetLastError = true)]
        private static extern bool QueryServiceStatusEx(IntPtr service, int level, out ServiceStatus status, uint size, out uint needed);
        [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool QueryServiceConfig(IntPtr service, IntPtr buffer, uint size, out uint needed);
        [DllImport("advapi32.dll")]
        private static extern bool CloseServiceHandle(IntPtr handle);
        [StructLayout(LayoutKind.Sequential)]
        private struct Info
        {
            public uint attributes;
            public System.Runtime.InteropServices.ComTypes.FILETIME creation;
            public System.Runtime.InteropServices.ComTypes.FILETIME access;
            public System.Runtime.InteropServices.ComTypes.FILETIME write;
            public uint volume;
            public uint high;
            public uint low;
            public uint links;
            public uint indexHigh;
            public uint indexLow;
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        public static extern SafeFileHandle CreateFile(string path, uint access, uint share, IntPtr security, uint disposition, uint flags, IntPtr template);
        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool GetFileInformationByHandle(SafeFileHandle handle, out Info information);
        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool DeviceIoControl(SafeFileHandle handle, uint code, IntPtr input, int inputSize, byte[] output, int capacity, out int used, IntPtr overlapped);
        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool SetFileInformationByHandle(SafeFileHandle handle, int information, byte[] data, uint size);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.U1)]
        public static extern bool CreateSymbolicLink(string link, string target, uint flags);
        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern bool GetNamedPipeServerProcessId(SafePipeHandle pipe, out uint processId);
        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern bool GetNamedPipeClientProcessId(SafePipeHandle pipe, out uint processId);
        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern IntPtr OpenProcess(uint access, bool inherit, int processId);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool QueryFullProcessImageName(IntPtr handle, uint flags, StringBuilder output, ref int count);
        [DllImport("kernel32.dll")]
        private static extern bool CloseHandle(IntPtr handle);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool GetVolumeInformationByHandleW(SafeFileHandle handle, StringBuilder volume, uint volumeSize, out uint serial, out uint maximum, out uint flags, StringBuilder filesystem, uint filesystemSize);
        [DllImport("shell32.dll")]
        private static extern int SHGetKnownFolderPath(ref Guid folder, uint flags, IntPtr token, out IntPtr path);
        public static string ProcessPath(int processId)
        {
            IntPtr handle = OpenProcess(0x1000, false, processId);
            if (handle == IntPtr.Zero)
            {
                throw new IOException("Cannot identify process.");
            }

            try
            {
                var output = new StringBuilder(32768);
                int count = output.Capacity;
                if (!QueryFullProcessImageName(handle, 0, output, ref count))
                {
                    throw new IOException("Cannot identify process path.");
                }

                return output.ToString();
            }
            finally
            {
                CloseHandle(handle);
            }
        }

        public static void VerifyBrokerServer(uint processId)
        {
            IntPtr manager = OpenSCManager(null, null, 1);
            if (manager == IntPtr.Zero)
            {
                throw new IOException("Cannot inspect the installed link service.");
            }

            try
            {
                IntPtr service = OpenService(manager, LinkClient.Service, 5);
                if (service == IntPtr.Zero)
                {
                    throw new IOException("The Desktop link service is not installed. Run setup.");
                }

                try
                {
                    ServiceStatus status;
                    uint needed;
                    if (!QueryServiceStatusEx(service, 0, out status, (uint)Marshal.SizeOf(typeof(ServiceStatus)), out needed) || status.state != 4 || status.pid != processId)
                    {
                        throw new IOException("Unexpected Desktop link service process.");
                    }

                    QueryServiceConfig(service, IntPtr.Zero, 0, out needed);
                    if (needed == 0 || needed > 32768)
                    {
                        throw new IOException("Invalid link service configuration.");
                    }

                    IntPtr buffer = Marshal.AllocHGlobal((int)needed);
                    try
                    {
                        if (!QueryServiceConfig(service, buffer, needed, out needed))
                        {
                            throw new IOException("Cannot inspect link service configuration.");
                        }

                        var config = (ServiceConfig)Marshal.PtrToStructure(buffer, typeof(ServiceConfig));
                        string image = Marshal.PtrToStringUni(config.binary).Trim().Trim('"');
                        string expected = System.IO.Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "JafLink.exe");
                        if (!String.Equals(image, expected, StringComparison.OrdinalIgnoreCase))
                        {
                            throw new IOException("Unexpected Desktop link service executable.");
                        }
                    }
                    finally
                    {
                        Marshal.FreeHGlobal(buffer);
                    }
                }
                finally
                {
                    CloseServiceHandle(service);
                }
            }
            finally
            {
                CloseServiceHandle(manager);
            }
        }

        public static string KnownFolder(Guid folder, IntPtr token)
        {
            IntPtr value;
            int result = SHGetKnownFolderPath(ref folder, 0, token, out value);
            if (result != 0)
            {
                Marshal.ThrowExceptionForHR(result);
            }

            try
            {
                return Marshal.PtrToStringUni(value);
            }
            finally
            {
                Marshal.FreeCoTaskMem(value);
            }
        }

        public static SafeFileHandle OpenLink(string path, bool delete)
        {
            return CreateFile(path, 0x80u | (delete ? 0x10000u : 0u), 3, IntPtr.Zero, 3, 0x02200000, IntPtr.Zero);
        }

        public static string FileIdentity(SafeFileHandle file)
        {
            Info info;
            if (file.IsInvalid || !GetFileInformationByHandle(file, out info))
            {
                throw new IOException("Cannot inspect Desktop entry.");
            }

            return info.volume.ToString("x8") + ":" + info.indexHigh.ToString("x8") + info.indexLow.ToString("x8");
        }

        public static string ReadLinkTarget(SafeFileHandle file)
        {
            byte[] buffer = new byte[16384];
            int used;
            if (!DeviceIoControl(file, 0x900a8, IntPtr.Zero, 0, buffer, buffer.Length, out used, IntPtr.Zero))
            {
                return null;
            }

            if (used < 20 || BitConverter.ToUInt32(buffer, 0) != 0xa000000c)
            {
                return null;
            }

            int start = 20 + BitConverter.ToUInt16(buffer, 8);
            int length = BitConverter.ToUInt16(buffer, 10);
            if (start + length > used || (BitConverter.ToUInt32(buffer, 16) & 1) != 0)
            {
                return null;
            }

            string target = Encoding.Unicode.GetString(buffer, start, length);
            return target.StartsWith(@"\??\") ? target.Substring(4) : target;
        }

        public static bool RemoveOwned(string path, string target, string identity)
        {
            using (var file = OpenLink(path, true))
            {
                if (file.IsInvalid)
                {
                    return Marshal.GetLastWin32Error() == 2 || Marshal.GetLastWin32Error() == 3;
                }

                if (FileIdentity(file) != identity || !String.Equals(ReadLinkTarget(file), target, StringComparison.OrdinalIgnoreCase))
                {
                    return false;
                }

                if (!SetFileInformationByHandle(file, 4, new byte[] { 1 }, 1))
                {
                    throw new IOException("The Desktop link is busy; close its Properties window and retry.");
                }

                return true;
            }
        }

        public static bool IsRegular(SafeFileHandle file)
        {
            Info info;
            return !file.IsInvalid && GetFileInformationByHandle(file, out info) && (info.attributes & 0x410) == 0;
        }

        public static string MountTarget(SafeFileHandle file)
        {
            byte[] bytes = new byte[16384];
            int used;
            if (!DeviceIoControl(file, 0x900a8, IntPtr.Zero, 0, bytes, bytes.Length, out used, IntPtr.Zero) || used < 16 || BitConverter.ToUInt32(bytes, 0) != 0xa0000003)
            {
                return null;
            }

            int start = 16 + BitConverter.ToUInt16(bytes, 8);
            int length = BitConverter.ToUInt16(bytes, 10);
            return start + length <= used ? Encoding.Unicode.GetString(bytes, start, length) : null;
        }

        public static void RemoveDormantMount(string path, string identity, string target)
        {
            using (var link = OpenLink(path, true))
            {
                if (link.IsInvalid)
                {
                    int missing = Marshal.GetLastWin32Error();
                    if (missing == 2 || missing == 3)
                    {
                        return;
                    }

                    throw new IOException("The previous private mount could not be inspected; it was left untouched.");
                }

                if (String.IsNullOrEmpty(identity) || String.IsNullOrEmpty(target) || FileIdentity(link) != identity || !String.Equals(MountTarget(link), target, StringComparison.Ordinal))
                {
                    throw new IOException("The previous mount no longer matches this application's ownership record; it was left untouched.");
                }

                using (var live = CreateFile(path, 0x80, 7, IntPtr.Zero, 3, 0x02000000, IntPtr.Zero))
                {
                    if (!live.IsInvalid)
                    {
                        throw new IOException("The previous private mount is still accessible; it was left untouched.");
                    }

                    int error = Marshal.GetLastWin32Error();
                    if (error != 2 && error != 3 && error != 55 && error != 433 && error != 1167 && error != 1005)
                    {
                        throw new IOException("The previous private mount cannot be confirmed inactive; it was left untouched (" + error + ").");
                    }
                }

                if (!SetFileInformationByHandle(link, 4, new byte[] { 1 }, 1))
                {
                    throw new IOException("The inactive private mount is busy; it was left untouched.");
                }
            }
        }

        public static void RetireArchived(SafeFileHandle file)
        {
            if (!IsRegular(file) || !SetFileInformationByHandle(file, 4, new byte[] { 1 }, 1))
            {
                throw new IOException("Saved Desktop file is busy; its original was preserved.");
            }
        }

        public static void NoReparseAncestors(string directory)
        {
            for (string path = directory; !String.IsNullOrEmpty(path); path = System.IO.Path.GetDirectoryName(path))
            {
                if (!Directory.Exists(path) || (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
                {
                    throw new IOException("Desktop links require existing local directories without reparse ancestry.");
                }

                if (path == System.IO.Path.GetPathRoot(path))
                {
                    break;
                }
            }
        }

        public static void VerifyStoryTarget(string local, string fileName = LinkClient.DefaultFileName)
        {
            if (!System.IO.Path.IsPathRooted(local) || local.StartsWith(@"\\"))
            {
                throw new IOException("A local AppData folder is required.");
            }

            string root = System.IO.Path.Combine(local, LinkClient.DataFolder);
            NoReparseAncestors(root);
            string marker = System.IO.Path.Combine(root, LinkClient.Marker);
            if (!File.Exists(marker) || (File.GetAttributes(marker) & FileAttributes.ReparsePoint) != 0 || File.ReadAllText(marker) != LinkClient.OwnerId)
            {
                throw new IOException("The application data folder is not owned by this app.");
            }

            using (var target = CreateFile(System.IO.Path.Combine(root, "mount", LinkClient.ValidateFileName(fileName)), 0x80, 7, IntPtr.Zero, 3, 0, IntPtr.Zero))
            {
                if (target.IsInvalid)
                {
                    throw new IOException("The private filesystem is not ready.");
                }

                uint serial;
                uint max;
                uint flags;
                var name = new StringBuilder(64);
                var label = new StringBuilder(64);
                if (!GetVolumeInformationByHandleW(target, label, 64, out serial, out max, out flags, name, 64))
                {
                    throw new IOException("Unable to verify the private filesystem: " + Marshal.GetLastWin32Error());
                }

                if (name.ToString() != "JAF")
                {
                    throw new IOException("Desktop links can target only this application's live WinFsp filesystem; received " + name.ToString() + ".");
                }
            }
        }
    }
}
