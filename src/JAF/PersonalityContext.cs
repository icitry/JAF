using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.Serialization;

namespace JAF
{
    [DataContract]
    internal sealed class PersonalityContext
    {
        [DataMember(Name = "mood")]
        public string Mood = "curious";
        [DataMember(Name = "visits")]
        public ulong Visits;
        [DataMember(Name = "last_event")]
        public string Last = "nobody";
        [DataMember(Name = "last_edit")]
        public string Edit = "";
        [DataMember(Name = "recent")]
        public List<string> Recent = new List<string>();
        [DataMember(Name = "user_message")]
        public string Message = "";
        [DataMember(Name = "behavior")]
        public string Behavior = "";
        [DataMember(Name = "action")]
        public string Action = "ordinary";
        [DataMember(Name = "cover_story")]
        public string Claim = "I'm a perfectly normal file.";
        [DataMember(Name = "effect")]
        public string Effect = "The ordinary views are available.";
        public ulong Revision;
        public ulong Generation;

        public string CacheKey
        {
            get
            {
                return Behavior + ":" + Generation;
            }
        }

        public static PersonalityContext Read(AppStore store)
        {
            var context = new PersonalityContext();
            int tone = 0;
            foreach (string raw in PersonalityFiles.Read(Path.Combine(PersonalityFiles.StoryPath(store), "story.ini"), 65536).Split('\n'))
            {
                string line = raw.TrimEnd('\r');
                int separator = line.IndexOf('=');
                if (separator < 0)
                {
                    continue;
                }

                string key = line.Substring(0, separator);
                string value = line.Substring(separator + 1);
                if (key == "behavior.key")
                {
                    context.Behavior = value;
                }
                else if (key == "behavior.action" || key == "behavior.effect-action")
                {
                    context.Action = value;
                }
                else if (key == "behavior.claim")
                {
                    context.Claim = PersonalityFiles.DecodeHex(value);
                }
                else if (key == "behavior.effect")
                {
                    context.Effect = PersonalityFiles.DecodeHex(value);
                }
                else if (key == "revision")
                {
                    context.Revision = UInt64.Parse(value);
                }
                else if (key == "edits")
                {
                    context.Generation = UInt64.Parse(value);
                }
                else if (key == "last")
                {
                    context.Last = value;
                }
                else if (key == "edit-kind")
                {
                    context.Edit = value;
                }
                else if (key == "tone")
                {
                    tone = Int32.Parse(value);
                }
                else if (key.StartsWith("visits.", StringComparison.Ordinal))
                {
                    context.Visits = Math.Min(1000000, context.Visits + Math.Min(1000000, UInt64.Parse(value)));
                }
                else if (key == "message")
                {
                    context.Message = PersonalityFiles.TrimText(PersonalityFiles.DecodeHex(value), 384);
                }
                else if (key == "submission" && value.Length != 0)
                {
                    context.Message = PersonalityFiles.TrimText(PersonalityFiles.DecodeHex(value), 384);
                }
                else if (key == "history")
                {
                    context.Recent.Add(PersonalityFiles.TrimText(PersonalityFiles.DecodeHex(value), 80));
                    while (context.Recent.Count > 6)
                    {
                        context.Recent.RemoveAt(0);
                    }
                }
            }

            context.Mood = tone > 0 ? "warm" : tone < 0 ? "wary" : context.Visits >= 4 ? "playful" : "curious";
            return context;
        }
    }
}
