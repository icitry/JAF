using System;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Security.Cryptography;
using System.Threading;

namespace JAF
{
    internal sealed class ModelChoice
    {
        public string Id;
        public string Name;
        public long Bytes;
        public bool Runtime;
        public bool Installed;
        public override string ToString()
        {
            return Name;
        }
    }

    internal static class ModelCatalog
    {
        public static ModelChoice[] Available(System.Collections.Generic.List<string> installed)
        {
            var entries = new System.Collections.Generic.List<ModelChoice>
            {
                new ModelChoice
                {
                    Id = "ollama-runtime",
                    Name = "Ollama (runtime)",
                    Bytes = RuntimeInstaller.Bytes,
                    Runtime = true,
                    Installed = LocalOllama.FindRuntime().Length != 0
                },
                new ModelChoice
                {
                    Id = LocalModels.Recommended,
                    Name = "Qwen 2.5 (500 million parameters, recommended)",
                    Bytes = 398000000
                },
                new ModelChoice
                {
                    Id = "smollm2:135m",
                    Name = "SmolLM2 (135 million parameters)",
                    Bytes = 271000000
                },
                new ModelChoice
                {
                    Id = "smollm2:360m",
                    Name = "SmolLM2 (360 million parameters)",
                    Bytes = 726000000
                }
            };
            foreach (var item in entries)
            {
                if (!item.Runtime)
                {
                    item.Installed = installed.Contains(item.Id);
                }
            }

            foreach (string id in installed)
            {
                if (entries.Exists(delegate (ModelChoice item)
                {
                    return item.Id == id;
                }))
                {
                    continue;
                }

                entries.Add(new ModelChoice { Id = id, Name = id, Installed = true });
            }

            return entries.ToArray();
        }

        public static string Size(long bytes)
        {
            return bytes >= 1000000000 ? (bytes / 1000000000.0).ToString("0.00", System.Globalization.CultureInfo.InvariantCulture) + " GB" : (bytes / 1000000.0).ToString("0", System.Globalization.CultureInfo.InvariantCulture) + " MB";
        }
    }

    internal static class RuntimeInstaller
    {
        public const long Bytes = 1857663944;
        private const string Hash = "84db4f756ddc9e091142a85cdc0f7ae5db68bc9b3e075f114388b326f8ed912d";
        private const string Url = "https://github.com/ollama/ollama/releases/download/v0.40.16/OllamaSetup.exe";
        internal static bool Verify(string path)
        {
            if (!File.Exists(path) || new FileInfo(path).Length != Bytes || (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
            {
                return false;
            }

            using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                using (var sha = SHA256.Create())
                {
                    return BitConverter.ToString(sha.ComputeHash(stream)).Replace("-", "").ToLowerInvariant() == Hash;
                }
            }
        }

        public static string Download(AppStore store, Action<string> progress, CancellationToken cancel)
        {
            string directory = Path.Combine(store.ControlRoot, "downloads");
            AppStore.CheckAncestors(directory);
            Directory.CreateDirectory(directory);
            string target = Path.Combine(directory, "OllamaSetup-v0.40.16.exe");
            if (Verify(target))
            {
                cancel.ThrowIfCancellationRequested();
                return target;
            }

            AppStore.CheckAncestors(target);
            if (File.Exists(target) && (File.GetAttributes(target) & FileAttributes.ReparsePoint) != 0)
            {
                throw new IOException("The installer cache is a link. It was left untouched.");
            }

            string temp = Path.Combine(directory, Guid.NewGuid().ToString("N") + ".download");
            var request = (HttpWebRequest)WebRequest.Create(Url);
            request.Timeout = 60000;
            request.ReadWriteTimeout = 60000;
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
                    try
                    {
                        cancel.ThrowIfCancellationRequested();
                        using (var response = (HttpWebResponse)request.GetResponse())
                        {
                            if (response.StatusCode != HttpStatusCode.OK || response.ResponseUri.Scheme != "https")
                            {
                                throw new IOException("The official Ollama download could not be opened.");
                            }

                            using (var input = response.GetResponseStream())
                            {
                                using (var output = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.Read))
                                {
                                    byte[] buffer = new byte[65536];
                                    long total = 0;
                                    int length;
                                    int last = -1;
                                    while ((length = input.Read(buffer, 0, buffer.Length)) > 0)
                                    {
                                        cancel.ThrowIfCancellationRequested();
                                        total += length;
                                        if (total > Bytes)
                                        {
                                            throw new IOException("The Ollama installer download was larger than expected.");
                                        }

                                        output.Write(buffer, 0, length);
                                        int percent = (int)(100 * total / Bytes);
                                        if (percent != last)
                                        {
                                            last = percent;
                                            progress("Downloading Ollama: " + percent + "%");
                                        }
                                    }

                                    output.Flush(true);
                                }
                            }
                        }

                        progress("Verifying Ollama download…");
                        if (!Verify(temp))
                        {
                            throw new IOException("The Ollama download is incomplete or failed verification. Press Download to retry.");
                        }

                        cancel.ThrowIfCancellationRequested();
                        if (File.Exists(target))
                        {
                            File.Replace(temp, target, null);
                        }
                        else
                        {
                            File.Move(temp, target);
                        }

                        return target;
                    }
                    finally
                    {
                        if (File.Exists(temp))
                        {
                            File.Delete(temp);
                        }
                    }
                }
            }
        }

        public static void Launch(string verifiedPath)
        {
            if (!Verify(verifiedPath))
            {
                throw new IOException("The installer failed verification; it was not started.");
            }

            Process.Start(new ProcessStartInfo(verifiedPath) { UseShellExecute = true });
        }
    }
}
