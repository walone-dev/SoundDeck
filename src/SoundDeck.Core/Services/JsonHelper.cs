using System;
using System.IO;
using System.Runtime.Serialization.Json;
using System.Text;
using System.Threading;

namespace SoundDeck.Core.Services
{
    public static class JsonHelper
    {
        public static string ReadAllTextWithRetry(string path)
        {
            for (int attempt = 0; attempt < 4; attempt++)
            {
                try
                {
                    return File.ReadAllText(path, Encoding.UTF8);
                }
                catch (Exception ex)
                {
                    bool transient = ex is IOException || ex is UnauthorizedAccessException;
                    if (!transient || attempt == 3)
                    {
                        throw;
                    }
                    Thread.Sleep(50 * (attempt + 1));
                }
            }
            return string.Empty;
        }

        public static void AtomicWriteWithRetry(string targetPath, string tempPath, string content)
        {
            string uniqueTemp = targetPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                for (int attempt = 0; attempt < 4; attempt++)
                {
                    try
                    {
                        File.WriteAllText(uniqueTemp, content, Encoding.UTF8);
                        if (File.Exists(targetPath))
                        {
                            try
                            {
                                File.Replace(uniqueTemp, targetPath, null);
                            }
                            catch (IOException)
                            {
                                File.Copy(uniqueTemp, targetPath, true);
                                try { File.Delete(uniqueTemp); } catch { }
                            }
                        }
                        else
                        {
                            File.Move(uniqueTemp, targetPath);
                        }
                        return;
                    }
                    catch (Exception ex)
                    {
                        bool transient = ex is IOException || ex is UnauthorizedAccessException;
                        if (!transient || attempt == 3)
                        {
                            throw;
                        }
                        Thread.Sleep(40 * (attempt + 1));
                    }
                }
            }
            finally
            {
                try
                {
                    if (File.Exists(uniqueTemp))
                    {
                        File.Delete(uniqueTemp);
                    }
                }
                catch { }
            }
        }

        public static string Serialize<T>(T obj)
        {
            var serializer = new DataContractJsonSerializer(typeof(T));
            using (var ms = new MemoryStream())
            {
                using (var writer = JsonReaderWriterFactory.CreateJsonWriter(ms, Encoding.UTF8, true, true, "  "))
                {
                    serializer.WriteObject(writer, obj);
                    writer.Flush();
                }
                return Encoding.UTF8.GetString(ms.ToArray());
            }
        }

        public static T Deserialize<T>(string json)
        {
            if (string.IsNullOrWhiteSpace(json))
            {
                return default(T);
            }
            var serializer = new DataContractJsonSerializer(typeof(T));
            var bytes = Encoding.UTF8.GetBytes(json);
            using (var ms = new MemoryStream(bytes))
            {
                return (T)serializer.ReadObject(ms);
            }
        }
    }
}
