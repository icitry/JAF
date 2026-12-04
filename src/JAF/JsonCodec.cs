using System.IO;
using System.Runtime.Serialization.Json;
using System.Text;

namespace JAF
{
    internal static class JsonCodec
    {
        public static string Write<T>(T value)
        {
            using (var memory = new MemoryStream())
            {
                new DataContractJsonSerializer(typeof(T)).WriteObject(memory, value);
                return Encoding.UTF8.GetString(memory.ToArray());
            }
        }

        public static T Read<T>(string value)
        {
            using (var memory = new MemoryStream(Encoding.UTF8.GetBytes(value)))
            {
                return (T)new DataContractJsonSerializer(typeof(T)).ReadObject(memory);
            }
        }
    }
}
