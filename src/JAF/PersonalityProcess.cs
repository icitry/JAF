using System;
using System.Diagnostics;

namespace JAF
{
    internal sealed class PersonalityProcess : IDisposable
    {
        public readonly LocalOllama LocalServer = new LocalOllama();
        private readonly AppStore store;
        private Process process;
        private IntPtr job;
        private string token = "";
        private DateTime next = DateTime.MinValue;
        public PersonalityProcess(AppStore storage)
        {
            store = storage;
        }

        public void Tick(Status status)
        {
            if (DateTime.UtcNow < next)
            {
                return;
            }

            next = DateTime.UtcNow.AddSeconds(1);
            try
            {
                var options = PersonalityOptions.Load(store);
                PersonalityFiles.WriteMode(store, options);
                if (!options.Enabled || status.Phase != "running")
                {
                    Stop();
                    LocalServer.Idle();
                    return;
                }

                options.Validate();
                if (!LocalModels.IsOllama(options.Server))
                {
                    LocalServer.Idle();
                }

                if (process != null && process.HasExited)
                {
                    Stop();
                    next = DateTime.UtcNow.AddSeconds(10);
                    return;
                }

                if (process != null && token == options.Token)
                {
                    return;
                }

                Stop();
                token = options.Token;
                process = WindowsApi.StartOwned(System.Reflection.Assembly.GetExecutingAssembly().Location, "--personality-worker --data-dir " + WindowsApi.Quote(store.Root), out job);
            }
            catch
            {
                Stop();
                next = DateTime.UtcNow.AddSeconds(10);
                try
                {
                    PersonalityFiles.WriteMode(store, new PersonalityOptions());
                }
                catch
                {
                }
            }
        }

        private void Stop()
        {
            if (job != IntPtr.Zero)
            {
                WindowsApi.CloseHandle(job);
                job = IntPtr.Zero;
            }

            if (process != null)
            {
                process.Dispose();
                process = null;
            }

            token = "";
        }

        public void Dispose()
        {
            Stop();
            LocalServer.Dispose();
        }
    }
}
