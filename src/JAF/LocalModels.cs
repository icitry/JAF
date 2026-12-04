using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Runtime.Serialization;
using System.Text;
using System.Threading;

namespace JAF
{
    [DataContract]
    internal sealed class ModelEntry
    {
        [DataMember(Name = "id")]
        public string Id = null;
    }

    [DataContract]
    internal sealed class ModelList
    {
        [DataMember(Name = "data")]
        public ModelEntry[] Data = null;
    }

    [DataContract]
    internal sealed class PullRequest
    {
        [DataMember(Name = "model")]
        public string Model = LocalModels.Recommended;
        [DataMember(Name = "stream")]
        public bool Stream = true;
    }

    [DataContract]
    internal sealed class PullProgress
    {
        [DataMember(Name = "status")]
        public string Status = null;
        [DataMember(Name = "error")]
        public string Error = null;
        [DataMember(Name = "total")]
        public long Total = 0;
        [DataMember(Name = "completed")]
        public long Completed = 0;
    }

    [DataContract]
    internal sealed class LoadOptions
    {
        [DataMember(Name = "num_ctx")]
        public int Context = 1024;
        [DataMember(Name = "num_thread")]
        public int Threads = 2;
        [DataMember(Name = "num_predict")]
        public int Limit = 40;
        [DataMember(Name = "temperature")]
        public double Temperature = 0.5;
    }

    [DataContract]
    internal sealed class LoadRequest
    {
        [DataMember(Name = "model")]
        public string Model;
        [DataMember(Name = "stream")]
        public bool Stream = false;
        [DataMember(Name = "keep_alive")]
        public string Keep = "5m";
        [DataMember(Name = "options")]
        public LoadOptions Options = new LoadOptions();
    }

    [DataContract]
    internal sealed class ShowRequest
    {
        [DataMember(Name = "model")]
        public string Model;
    }

    [DataContract]
    internal sealed class ShowReply
    {
        [DataMember(Name = "remote_model")]
        public string RemoteModel = null;
        [DataMember(Name = "remote_host")]
        public string RemoteHost = null;
    }

    internal static class LocalModels
    {
        public const string Recommended = "qwen2.5:0.5b";
        public const string DefaultServer = "http://127.0.0.1:11434/v1";
        public static bool IsOllama(string server)
        {
            try
            {
                return new Uri(server).GetLeftPart(UriPartial.Authority) == "http://127.0.0.1:11434";
            }
            catch
            {
                return false;
            }
        }

        public static string Endpoint(string server, string route)
        {
            var options = new PersonalityOptions
            {
                Server = server
            };
            options.Validate();
            return new Uri(options.Server).GetLeftPart(UriPartial.Authority) + route;
        }

        public static bool ValidModel(string id)
        {
            try
            {
                new PersonalityOptions
                {
                    Model = id
                }.Validate();
                return true;
            }
            catch
            {
                return false;
            }
        }

        private static HttpWebRequest Request(string server, string route, string body, int timeout)
        {
            var request = (HttpWebRequest)WebRequest.Create(Endpoint(server, route));
            request.Proxy = null;
            request.AllowAutoRedirect = false;
            request.KeepAlive = false;
            request.Timeout = timeout;
            request.ReadWriteTimeout = timeout;
            request.ServicePoint.Expect100Continue = false;
            if (body != null)
            {
                request.Method = "POST";
                request.ContentType = "application/json";
            }

            return request;
        }

        private static void Send(HttpWebRequest request, string body)
        {
            if (body == null)
            {
                return;
            }

            byte[] bytes = Encoding.UTF8.GetBytes(body);
            request.ContentLength = bytes.Length;
            using (var stream = request.GetRequestStream())
            {
                stream.Write(bytes, 0, bytes.Length);
            }
        }

        internal static string Read(string server, string route, string body, int timeout, CancellationToken cancel)
        {
            var request = Request(server, route, body, timeout);
            using (cancel.Register(delegate
            {
                request.Abort();
            }))
            {
                using (var deadline = new Timer(delegate
                {
                    request.Abort();
                }, null, timeout, Timeout.Infinite))
                {
                    cancel.ThrowIfCancellationRequested();
                    Send(request, body);
                    using (var response = (HttpWebResponse)request.GetResponse())
                    {
                        if (response.StatusCode != HttpStatusCode.OK)
                        {
                            throw new IOException("The local server returned an unexpected response.");
                        }

                        using (var input = response.GetResponseStream())
                        {
                            using (var output = new MemoryStream())
                            {
                                var buffer = new byte[4096];
                                int length;
                                while ((length = input.Read(buffer, 0, buffer.Length)) > 0)
                                {
                                    if (output.Length + length > 131072)
                                    {
                                        throw new IOException("The local server response was too large.");
                                    }

                                    output.Write(buffer, 0, length);
                                }

                                return new UTF8Encoding(false, true).GetString(output.ToArray());
                            }
                        }
                    }
                }
            }
        }

        public static List<string> List(string server, CancellationToken cancel)
        {
            var reply = JsonCodec.Read<ModelList>(Read(server, "/v1/models", null, 8000, cancel));
            if (reply.Data == null)
            {
                throw new IOException("This server does not provide a model list.");
            }

            var models = new List<string>();
            foreach (var item in reply.Data)
            {
                if (item != null && ValidModel(item.Id) && !models.Contains(item.Id))
                {
                    models.Add(item.Id);
                }

                if (models.Count >= 256)
                {
                    break;
                }
            }

            models.Sort(StringComparer.OrdinalIgnoreCase);
            return models;
        }

        public static void LocalOnly(string server, string model, CancellationToken cancel)
        {
            if (!IsOllama(server))
            {
                return;
            }

            var show = JsonCodec.Read<ShowReply>(Read(server, "/api/show", JsonCodec.Write(new ShowRequest { Model = model }), 3000, cancel));
            if (!String.IsNullOrEmpty(show.RemoteHost) || !String.IsNullOrEmpty(show.RemoteModel))
            {
                throw new IOException("Choose a downloaded local model; this entry uses a remote server.");
            }
        }

        public static void Warm(string server, string model, CancellationToken cancel)
        {
            if (!ValidModel(model))
            {
                throw new IOException("Choose a model from the list.");
            }

            if (!IsOllama(server))
            {
                return;
            }

            LocalOnly(server, model, cancel);
            Read(server, "/api/generate", JsonCodec.Write(new LoadRequest { Model = model }), 120000, cancel);
        }

        public static void Download(string server, string model, Action<string> progress, CancellationToken cancel)
        {
            if (!IsOllama(server))
            {
                throw new IOException("The small-model download uses local Ollama. Choose the default server first.");
            }

            if (!ValidModel(model))
            {
                throw new IOException("Choose a local model from the list.");
            }

            var body = JsonCodec.Write(new PullRequest { Model = model });
            var request = Request(server, "/api/pull", body, 60000);
            bool success = false;
            using (cancel.Register(delegate
            {
                request.Abort();
            }))
            {
                using (var deadline = new Timer(delegate
                {
                    request.Abort();
                }, null, 1800000, Timeout.Infinite))
                {
                    cancel.ThrowIfCancellationRequested();
                    Send(request, body);
                    using (var response = (HttpWebResponse)request.GetResponse())
                    {
                        if (response.StatusCode != HttpStatusCode.OK)
                        {
                            throw new IOException("The model download could not start.");
                        }

                        using (var reader = new StreamReader(response.GetResponseStream(), new UTF8Encoding(false, true)))
                        {
                            int lines = 0;
                            while (!reader.EndOfStream)
                            {
                                cancel.ThrowIfCancellationRequested();
                                var line = new StringBuilder();
                                int character;
                                while ((character = reader.Read()) >= 0 && character != '\n')
                                {
                                    if (line.Length >= 8192)
                                    {
                                        throw new IOException("Invalid download progress.");
                                    }

                                    line.Append((char)character);
                                }

                                if (++lines > 100000)
                                {
                                    throw new IOException("Too many download updates.");
                                }

                                if (line.Length == 0)
                                {
                                    continue;
                                }

                                var item = JsonCodec.Read<PullProgress>(line.ToString());
                                if (!String.IsNullOrEmpty(item.Error))
                                {
                                    throw new IOException("Download failed. Check your internet connection and free disk space, then retry.");
                                }

                                if (item.Status == "success")
                                {
                                    success = true;
                                }

                                if (item.Total > 0 && item.Completed >= 0)
                                {
                                    progress("Downloading model: " + Math.Min(100, (int)(100.0 * item.Completed / item.Total)) + "%");
                                }
                                else
                                {
                                    progress(item.Status == "success" ? "Model downloaded." : "Downloading model…");
                                }
                            }
                        }
                    }
                }
            }

            if (!success)
            {
                throw new IOException("The download was interrupted. Retry to resume it.");
            }
        }

        public static string Explain(Exception error, string stage)
        {
            var web = error as WebException;
            if (web != null)
            {
                if (web.Status == WebExceptionStatus.Timeout || web.Status == WebExceptionStatus.RequestCanceled)
                {
                    return stage == "download" ? "Download timed out. Press Download to retry." : stage == "connect" ? "Ollama is still starting or not responding. The connection will retry automatically." : stage == "generate" ? "The local model did not finish in time." : "The local model did not finish in time. You can Save to retry in the background.";
                }

                var response = web.Response as HttpWebResponse;
                if (response != null)
                {
                    int code = (int)response.StatusCode;
                    response.Dispose();
                    return stage == "download" ? "Download failed (" + code + "). Check the connection, then press Download again." : code == 404 ? "Model not installed. Press Download first." : "Ollama returned an error (" + code + ").";
                }

                return stage == "download" ? "Download could not connect. Check your internet connection, then retry." : "Ollama is not responding. The connection will retry automatically.";
            }

            return error is IOException ? error.Message : "Could not complete " + stage + ". Please retry.";
        }
    }

    internal sealed class LocalOllama : IDisposable
    {
        private readonly object gate = new object();
        private Process process;
        private IntPtr job;
        private int leases;
        private bool disposed;
        public static string FindRuntime()
        {
            foreach (string root in new[]
            {
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "Ollama"),
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Ollama")
            }

            )
            {
                string file = Path.Combine(root, "ollama.exe");
                if (File.Exists(file))
                {
                    return file;
                }
            }

            return "";
        }

        public void Acquire()
        {
            lock (gate)
            {
                if (disposed)
                {
                    throw new ObjectDisposedException("LocalOllama");
                }

                leases++;
            }
        }

        public void Release()
        {
            lock (gate)
            {
                if (leases > 0)
                {
                    leases--;
                }
            }
        }

        public void Ensure(string server, CancellationToken cancel)
        {
            if (!LocalModels.IsOllama(server))
            {
                return;
            }

            cancel.ThrowIfCancellationRequested();
            try
            {
                LocalModels.List(server, cancel);
                return;
            }
            catch
            {
                cancel.ThrowIfCancellationRequested();
            }

            string executable = FindRuntime();
            if (executable.Length == 0)
            {
                throw new IOException("Ollama is needed first. Select it in the list and press Download.");
            }

            lock (gate)
            {
                if (disposed)
                {
                    throw new ObjectDisposedException("LocalOllama");
                }

                cancel.ThrowIfCancellationRequested();
                if (process == null || process.HasExited)
                {
                    Stop();
                    process = WindowsApi.StartOwned(executable, "serve", out job, new Dictionary<string, string> { { "OLLAMA_HOST", "127.0.0.1:11434" }, { "OLLAMA_NO_CLOUD", "1" }, { "OLLAMA_CONTEXT_LENGTH", "1024" }, { "OLLAMA_NUM_PARALLEL", "1" }, { "OLLAMA_MAX_LOADED_MODELS", "1" } });
                }
            }

            var end = DateTime.UtcNow.AddSeconds(40);
            while (DateTime.UtcNow < end)
            {
                cancel.ThrowIfCancellationRequested();
                try
                {
                    LocalModels.List(server, cancel);
                    return;
                }
                catch
                {
                    cancel.ThrowIfCancellationRequested();
                }

                if (cancel.WaitHandle.WaitOne(250))
                {
                    cancel.ThrowIfCancellationRequested();
                }
            }

            throw new IOException("Ollama has not finished starting. The connection will retry automatically.");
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
        }

        public void Idle()
        {
            lock (gate)
            {
                if (leases == 0)
                {
                    Stop();
                }
            }
        }

        public void Dispose()
        {
            lock (gate)
            {
                disposed = true;
                Stop();
            }
        }
    }
}
