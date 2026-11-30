using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading;

namespace WinTune
{
    public static class AuditLogger
    {
        public static readonly string DataDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
            "WinTune");

        public static readonly string LogsDir = Path.Combine(DataDir, "Logs");

        private static readonly string AuditFilePath = Path.Combine(LogsDir, "audit.jsonl");
        private static readonly object SyncRoot = new object();
        private static readonly Encoding Utf8NoBom = new UTF8Encoding(false);

        private static Mutex CreateAuditMutex()
        {
            try
            {
                return new Mutex(false, @"Global\WinTune.AuditLog.v1");
            }
            catch (UnauthorizedAccessException)
            {
                return new Mutex(false, @"Local\WinTune.AuditLog.v1");
            }
            catch
            {
                return null;
            }
        }

        public static void Log(string action, string target, string result, string detail)
        {
            string timestamp = DateTime.UtcNow.ToString("o");
            string jsonLine = string.Format(
                "{{\"timestamp\":\"{0}\",\"action\":\"{1}\",\"target\":\"{2}\",\"result\":\"{3}\",\"detail\":\"{4}\"}}",
                EscapeJson(timestamp),
                EscapeJson(action ?? string.Empty),
                EscapeJson(target ?? string.Empty),
                EscapeJson(result ?? string.Empty),
                EscapeJson(detail ?? string.Empty));

            lock (SyncRoot)
            {
                Mutex ipcMutex = CreateAuditMutex();
                bool acquired = false;
                try
                {
                    if (ipcMutex != null)
                    {
                        try
                        {
                            acquired = ipcMutex.WaitOne(500);
                        }
                        catch (AbandonedMutexException)
                        {
                            acquired = true;
                        }
                    }

                    if (!Directory.Exists(LogsDir))
                    {
                        Directory.CreateDirectory(LogsDir);
                    }

                    using (FileStream fs = new FileStream(AuditFilePath, FileMode.Append, FileAccess.Write, FileShare.ReadWrite))
                    using (StreamWriter writer = new StreamWriter(fs, Utf8NoBom))
                    {
                        writer.WriteLine(jsonLine);
                    }
                }
                catch (IOException)
                {
                }
                catch (UnauthorizedAccessException)
                {
                }
                finally
                {
                    if (acquired && ipcMutex != null)
                    {
                        try { ipcMutex.ReleaseMutex(); } catch { }
                    }
                    if (ipcMutex != null)
                    {
                        try { ipcMutex.Close(); } catch { }
                    }
                }
            }
        }

        public static List<string> ReadRecentLines(int maxLines)
        {
            List<string> results = new List<string>();
            if (maxLines <= 0)
            {
                return results;
            }

            lock (SyncRoot)
            {
                try
                {
                    if (!File.Exists(AuditFilePath))
                    {
                        return results;
                    }

                    Queue<string> window = new Queue<string>(maxLines);
                    using (FileStream fs = new FileStream(AuditFilePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                    using (StreamReader reader = new StreamReader(fs, Utf8NoBom))
                    {
                        string line;
                        while ((line = reader.ReadLine()) != null)
                        {
                            if (line.Length == 0)
                            {
                                continue;
                            }

                            if (window.Count >= maxLines)
                            {
                                window.Dequeue();
                            }

                            window.Enqueue(line);
                        }
                    }

                    results.AddRange(window);
                }
                catch (IOException)
                {
                }
                catch (UnauthorizedAccessException)
                {
                }
            }

            return results;
        }

        private static string EscapeJson(string value)
        {
            if (string.IsNullOrEmpty(value))
            {
                return string.Empty;
            }

            StringBuilder sb = new StringBuilder(value.Length + 16);
            for (int i = 0; i < value.Length; i++)
            {
                char ch = value[i];
                switch (ch)
                {
                    case '\\':
                        sb.Append("\\\\");
                        break;
                    case '"':
                        sb.Append("\\\"");
                        break;
                    case '\b':
                        sb.Append("\\b");
                        break;
                    case '\f':
                        sb.Append("\\f");
                        break;
                    case '\n':
                        sb.Append("\\n");
                        break;
                    case '\r':
                        sb.Append("\\r");
                        break;
                    case '\t':
                        sb.Append("\\t");
                        break;
                    default:
                        if (ch < ' ')
                        {
                            sb.AppendFormat("\\u{0:x4}", (int)ch);
                        }
                        else
                        {
                            sb.Append(ch);
                        }
                        break;
                }
            }

            return sb.ToString();
        }
    }
}
