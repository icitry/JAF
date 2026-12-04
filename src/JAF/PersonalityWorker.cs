using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.Serialization;
using System.Speech.AudioFormat;
using System.Speech.Synthesis;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;

namespace JAF
{
    [DataContract]
    internal sealed class PersonalityStatus
    {
        [DataMember]
        public string State;
        [DataMember]
        public string Mood;
        [DataMember]
        public long InferenceMs;
        [DataMember]
        public bool Audio;
        [DataMember]
        public string Token;
    }

    internal static class PersonalityWorker
    {
        public static int Run(AppStore store)
        {
            store.Initialize();
            string lastKey = "";
            string lastToken = "";
            string attemptToken = "";
            string preparedModel = "";
            ulong lastRevision = UInt64.MaxValue;
            DateTime next = DateTime.MinValue;
            using (var local = new LocalOllama())
            {
                while (true)
                {
                    try
                    {
                        var options = PersonalityOptions.Load(store);
                        attemptToken = options.Token;
                        if (!options.Enabled || !PersonalityFiles.IsOwned(store))
                        {
                            return 0;
                        }

                        options.Validate();
                        if (!Regex.IsMatch(options.Token ?? "", @"\A[0-9a-f]{32}\z"))
                        {
                            throw new IOException("Invalid personality configuration.");
                        }

                        var context = PersonalityContext.Read(store);
                        if (DateTime.UtcNow >= next && (context.CacheKey != lastKey || lastToken != options.Token || context.Revision != lastRevision))
                        {
                            next = DateTime.UtcNow.AddSeconds(5);
                            store.Save("personality-status.json", new PersonalityStatus { State = "Connecting…", Token = options.Token });
                            local.Ensure(options.Server, CancellationToken.None);
                            string modelKey = options.Server + ":" + options.Model;
                            if (preparedModel != modelKey)
                            {
                                store.Save("personality-status.json", new PersonalityStatus { State = "Loading model…", Token = options.Token });
                                LocalModels.Warm(options.Server, options.Model, CancellationToken.None);
                                preparedModel = modelKey;
                            }
                            else
                            {
                                LocalModels.LocalOnly(options.Server, options.Model, CancellationToken.None);
                            }

                            store.Save("personality-status.json", new PersonalityStatus { State = "Generating…", Token = options.Token });
                            var watch = Stopwatch.StartNew();
                            string reply = ReplyGenerator.Generate(options, context);
                            watch.Stop();
                            var beforeSpeech = PersonalityOptions.Load(store);
                            var beforeContext = PersonalityContext.Read(store);
                            if (!beforeSpeech.Enabled || beforeSpeech.Token != options.Token || beforeContext.CacheKey != context.CacheKey)
                            {
                                continue;
                            }

                            byte[] wave = null;
                            if (options.Speech)
                            {
                                try
                                {
                                    wave = Speech(reply);
                                }
                                catch
                                {
                                }
                            }

                            var current = PersonalityOptions.Load(store);
                            var latest = PersonalityContext.Read(store);
                            if (current.Enabled && current.Token == options.Token && latest.CacheKey == context.CacheKey)
                            {
                                string audio = "";
                                if (wave != null)
                                {
                                    audio = "personality-" + Guid.NewGuid().ToString("N") + ".wav";
                                    string path = Path.Combine(PersonalityFiles.StoryPath(store), audio);
                                    using (var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.Read))
                                    {
                                        file.Write(wave, 0, wave.Length);
                                        file.Flush(true);
                                    }
                                }

                                PersonalityFiles.WriteAtomic(Path.Combine(PersonalityFiles.StoryPath(store), "personality-reply.ini"), "token=" + options.Token + "\nbehavior=" + context.Behavior + "\ngeneration=" + context.Generation + "\nrevision=" + context.Revision + "\ntext=" + PersonalityFiles.EncodeHex(reply) + "\naudio=" + audio + "\n");
                                store.Save("personality-status.json", new PersonalityStatus { State = "Ready", Mood = context.Mood, InferenceMs = watch.ElapsedMilliseconds, Audio = wave != null, Token = options.Token });
                                lastKey = context.CacheKey;
                                lastToken = options.Token;
                                lastRevision = context.Revision;
                                Prune(store, audio);
                            }
                        }
                    }
                    catch (Exception error)
                    {
                        preparedModel = "";
                        try
                        {
                            store.Save("personality-status.json", new PersonalityStatus { State = LocalModels.Explain(error, "generate") + " Using Classic; retrying.", Token = attemptToken });
                        }
                        catch
                        {
                        }

                        next = DateTime.UtcNow.AddSeconds(15);
                    }

                    Thread.Sleep(500);
                }
            }
        }

        private static byte[] Speech(string text)
        {
            try
            {
                using (var voice = new SpeechSynthesizer())
                {
                    using (var wave = new MemoryStream())
                    {
                        using (var done = new ManualResetEvent(false))
                        {
                            voice.Rate = 1;
                            voice.SetOutputToAudioStream(wave, new SpeechAudioFormatInfo(16000, AudioBitsPerSample.Sixteen, AudioChannel.Mono));
                            voice.SpeakCompleted += delegate
                            {
                                done.Set();
                            };
                            voice.SpeakAsync(text);
                            if (!done.WaitOne(8000))
                            {
                                voice.SpeakAsyncCancelAll();
                                return null;
                            }

                            voice.SetOutputToNull();
                            byte[] pcm = wave.ToArray();
                            if (pcm.Length == 0 || pcm.Length > 524236)
                            {
                                return null;
                            }

                            using (var output = new MemoryStream())
                            {
                                using (var writer = new BinaryWriter(output))
                                {
                                    writer.Write(Encoding.ASCII.GetBytes("RIFF"));
                                    writer.Write(36 + pcm.Length);
                                    writer.Write(Encoding.ASCII.GetBytes("WAVEfmt "));
                                    writer.Write(16);
                                    writer.Write((short)1);
                                    writer.Write((short)1);
                                    writer.Write(16000);
                                    writer.Write(32000);
                                    writer.Write((short)2);
                                    writer.Write((short)16);
                                    writer.Write(Encoding.ASCII.GetBytes("data"));
                                    writer.Write(pcm.Length);
                                    writer.Write(pcm);
                                    return output.ToArray();
                                }
                            }
                        }
                    }
                }
            }
            catch
            {
                return null;
            }
        }

        private static void Prune(AppStore store, string keep)
        {
            try
            {
                var files = new DirectoryInfo(PersonalityFiles.StoryPath(store)).GetFiles("personality-*.wav");
                Array.Sort(files, delegate (FileInfo a, FileInfo b)
                {
                    return b.LastWriteTimeUtc.CompareTo(a.LastWriteTimeUtc);
                });
                for (int i = 4; i < files.Length; i++)
                {
                    if (files[i].Name == keep || !Regex.IsMatch(files[i].Name, @"\Apersonality-[0-9a-f]{32}\.wav\z"))
                    {
                        continue;
                    }

                    try
                    {
                        if ((files[i].Attributes & FileAttributes.ReparsePoint) == 0)
                        {
                            files[i].Delete();
                        }
                    }
                    catch (IOException)
                    {
                    }
                }
            }
            catch (IOException)
            {
            }
        }
    }
}
