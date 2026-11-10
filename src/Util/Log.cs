using System;
using System.IO;

namespace MSCCoop
{
    static class Log
    {
        static StreamWriter file;
        public static bool Verbose = true;
        public static string LastError = "";

        public static void Init(string dir)
        {
            try
            {
                Directory.CreateDirectory(dir);
                file = new StreamWriter(Path.Combine(dir, "coop_log.txt"), false);
                file.AutoFlush = true;
            }
            catch (Exception e)
            {
                UnityEngine.Debug.LogError("[MSCCoop] log init failed: " + e);
            }
        }

        static void Write(string level, string msg)
        {
            string line = "[" + DateTime.Now.ToString("HH:mm:ss.fff") + "][" + level + "] " + msg;
            try { if (file != null) file.WriteLine(line); } catch { }
            UnityEngine.Debug.Log("[MSCCoop] " + line);
        }

        public static void Info(string msg) { Write("INF", msg); }
        public static void Dbg(string msg) { if (Verbose) Write("DBG", msg); }

        public static void Warn(string msg)
        {
            Write("WRN", msg);
            try { MSCLoader.ModConsole.Warning("[Coop] " + msg); } catch { }
        }

        public static void Error(string msg)
        {
            LastError = msg;
            Write("ERR", msg);
            try { MSCLoader.ModConsole.Error("[Coop] " + msg); } catch { }
        }
    }
}
