using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

namespace JAF
{
    internal static class WindowsApi
    {
        private const uint KillOnJobClose = 0x2000;
        private const int ExtendedJobLimits = 9;
        private const uint CreateSuspended = 0x4;
        private const uint CreateNewConsole = 0x10;
        private const uint UnicodeEnvironment = 0x400;
        private const uint UseShowWindow = 1;
        private const short HiddenWindow = 0;
        public delegate bool Handler(uint signal);
        private static Handler ignore = delegate
        {
            return true;
        };
        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        public struct Startup
        {
            public uint size;
            public string reserved;
            public string desktop;
            public string title;
            public uint positionX;
            public uint positionY;
            public uint width;
            public uint height;
            public uint columns;
            public uint rows;
            public uint fillAttributes;
            public uint flags;
            public short show;
            public short reservedSize;
            public IntPtr reservedData;
            public IntPtr input;
            public IntPtr output;
            public IntPtr error;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct ProcessInfo
        {
            public IntPtr process;
            public IntPtr thread;
            public uint processId;
            public uint threadId;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct JobBasic
        {
            public long processTime;
            public long jobTime;
            public uint flags;
            public UIntPtr minWorkingSet;
            public UIntPtr maxWorkingSet;
            public uint activeProcesses;
            public UIntPtr affinity;
            public uint priority;
            public uint scheduling;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct IoCounters
        {
            public ulong readOperations;
            public ulong writeOperations;
            public ulong otherOperations;
            public ulong readBytes;
            public ulong writeBytes;
            public ulong otherBytes;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct JobLimits
        {
            public JobBasic basic;
            public IoCounters io;
            public UIntPtr processMemory;
            public UIntPtr jobMemory;
            public UIntPtr peakProcessMemory;
            public UIntPtr peakJobMemory;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct FileInfo
        {
            public uint attributes;
            public System.Runtime.InteropServices.ComTypes.FILETIME creation;
            public System.Runtime.InteropServices.ComTypes.FILETIME access;
            public System.Runtime.InteropServices.ComTypes.FILETIME write;
            public uint volume;
            public uint sizeHigh;
            public uint sizeLow;
            public uint links;
            public uint indexHigh;
            public uint indexLow;
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool CreateProcess(string application, StringBuilder command, IntPtr processSecurity, IntPtr threadSecurity, bool inherit, uint flags, IntPtr environment, string directory, ref Startup startup, out ProcessInfo process);
        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern IntPtr CreateJobObject(IntPtr security, string name);
        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool SetInformationJobObject(IntPtr job, int information, ref JobLimits limits, uint size);
        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool AssignProcessToJobObject(IntPtr job, IntPtr process);
        [DllImport("kernel32.dll")]
        private static extern uint ResumeThread(IntPtr thread);
        [DllImport("kernel32.dll")]
        private static extern bool TerminateProcess(IntPtr process, uint code);
        [DllImport("kernel32.dll")]
        public static extern bool CloseHandle(IntPtr handle);
        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool FreeConsole();
        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool AttachConsole(uint processId);
        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool SetConsoleCtrlHandler(Handler handler, bool add);
        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool SetConsoleCtrlHandler(IntPtr handler, bool add);
        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool GenerateConsoleCtrlEvent(uint signal, uint group);
        [DllImport("shell32.dll")]
        private static extern int SHGetKnownFolderPath(ref Guid id, uint flags, IntPtr token, out IntPtr path);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr CreateFile(string path, uint access, uint share, IntPtr security, uint disposition, uint flags, IntPtr template);
        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool GetFileInformationByHandle(IntPtr handle, out FileInfo info);
        public static string Desktop()
        {
            Guid id = new Guid("B4BFCC3A-DB2C-424C-B029-7FE99A87C641");
            IntPtr path;
            int result = SHGetKnownFolderPath(ref id, 0, IntPtr.Zero, out path);
            if (result != 0)
            {
                Marshal.ThrowExceptionForHR(result);
            }

            try
            {
                return Marshal.PtrToStringUni(path);
            }
            finally
            {
                Marshal.FreeCoTaskMem(path);
            }
        }

        public static string Identity(string path)
        {
            IntPtr handle = CreateFile(path, 0x80, 7, IntPtr.Zero, 3, 0x02200000, IntPtr.Zero);
            if (handle == new IntPtr(-1))
            {
                return "";
            }

            try
            {
                FileInfo info;
                if (!GetFileInformationByHandle(handle, out info))
                {
                    return "";
                }

                return info.volume.ToString("x8") + ":" + info.indexHigh.ToString("x8") + info.indexLow.ToString("x8");
            }
            finally
            {
                CloseHandle(handle);
            }
        }

        public static string Quote(string value)
        {
            var output = new StringBuilder("\"");
            int slashes = 0;
            foreach (char ch in value)
            {
                if (ch == '\\')
                {
                    slashes++;
                    continue;
                }

                if (ch == '\"')
                {
                    output.Append('\\', slashes * 2 + 1);
                    output.Append(ch);
                }
                else
                {
                    output.Append('\\', slashes);
                    output.Append(ch);
                }

                slashes = 0;
            }

            output.Append('\\', slashes * 2);
            output.Append('"');
            return output.ToString();
        }

        public static Process StartOwned(string executable, string arguments, out IntPtr job, IDictionary<string, string> environment = null)
        {
            job = CreateJobObject(IntPtr.Zero, null);
            if (job == IntPtr.Zero)
            {
                throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
            }

            var limits = new JobLimits();
            limits.basic.flags = KillOnJobClose;
            if (!SetInformationJobObject(job, ExtendedJobLimits, ref limits, (uint)Marshal.SizeOf(limits)))
            {
                CloseHandle(job);
                job = IntPtr.Zero;
                throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
            }

            var startup = new Startup();
            startup.size = (uint)Marshal.SizeOf(startup);
            startup.flags = UseShowWindow;
            startup.show = HiddenWindow;
            ProcessInfo info;
            IntPtr block = IntPtr.Zero;
            bool started;
            try
            {
                if (environment != null)
                {
                    var values = new SortedDictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                    foreach (System.Collections.DictionaryEntry item in Environment.GetEnvironmentVariables())
                    {
                        values[(string)item.Key] = (string)item.Value;
                    }

                    foreach (var item in environment)
                    {
                        values[item.Key] = item.Value;
                    }

                    var text = new StringBuilder();
                    foreach (var item in values)
                    {
                        text.Append(item.Key).Append('=').Append(item.Value).Append('\0');
                    }

                    text.Append('\0');
                    block = Marshal.StringToHGlobalUni(text.ToString());
                }

                uint flags = CreateSuspended | CreateNewConsole;
                if (block != IntPtr.Zero)
                {
                    flags |= UnicodeEnvironment;
                }

                started = CreateProcess(executable, new StringBuilder(Quote(executable) + " " + arguments), IntPtr.Zero, IntPtr.Zero, false, flags, block, Path.GetDirectoryName(executable), ref startup, out info);
            }
            catch
            {
                CloseHandle(job);
                job = IntPtr.Zero;
                throw;
            }
            finally
            {
                if (block != IntPtr.Zero)
                {
                    Marshal.FreeHGlobal(block);
                }
            }

            if (!started)
            {
                int code = Marshal.GetLastWin32Error();
                CloseHandle(job);
                job = IntPtr.Zero;
                throw new System.ComponentModel.Win32Exception(code);
            }

            try
            {
                if (!AssignProcessToJobObject(job, info.process))
                {
                    int code = Marshal.GetLastWin32Error();
                    TerminateProcess(info.process, 1);
                    throw new System.ComponentModel.Win32Exception(code, "Cannot establish safe filesystem ownership.");
                }

                Process process = Process.GetProcessById((int)info.processId);
                IntPtr cached = process.Handle;
                if (ResumeThread(info.thread) == uint.MaxValue)
                {
                    throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
                }

                return process;
            }
            catch
            {
                CloseHandle(job);
                job = IntPtr.Zero;
                throw;
            }
            finally
            {
                CloseHandle(info.thread);
                CloseHandle(info.process);
            }
        }

        public static void Signal(int processId, bool useBreak)
        {
            FreeConsole();
            if (!AttachConsole((uint)processId))
            {
                throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
            }

            try
            {
                SetConsoleCtrlHandler(ignore, true);
                SetConsoleCtrlHandler(IntPtr.Zero, true);
                if (!GenerateConsoleCtrlEvent(useBreak ? 1u : 0u, 0))
                {
                    throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
                }

                Thread.Sleep(250);
            }
            finally
            {
                FreeConsole();
            }
        }
    }
}
