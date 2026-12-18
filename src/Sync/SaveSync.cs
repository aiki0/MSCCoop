using System;
using System.Collections.Generic;
using System.IO;
using UnityEngine;

namespace MSCCoop.Sync
{
    /// <summary>
    /// Clients start from an exact copy of the host's save so both worlds begin identical
    /// (the biggest single source of desync in other MP mods is clients loading their own save).
    /// The client's own save is backed up first and restored when the session ends,
    /// including after a crash (restore marker is checked on next start).
    /// </summary>
    static class SaveSync
    {
        public static readonly string[] Files = { "defaultES2File.txt", "items.txt", "meshsave.txt", "graveyard.txt" };

        /// <summary>The game's save folder (the devtest points this and ES2 at a private copy).</summary>
        public static string SaveDir { get { return saveDirOverride ?? Application.persistentDataPath; } }
        static string saveDirOverride;
        public static void OverrideSaveDir(string dir) { saveDirOverride = dir; }
        static string backupDir;
        static string MarkerPath { get { return Path.Combine(backupDir, "RESTORE_PENDING"); } }

        public static void Init(string settingsDir)
        {
            backupDir = Path.Combine(settingsDir, "save_backup");
        }

        public static bool RestorePending { get { return backupDir != null && File.Exists(MarkerPath); } }

        // ------------------------------------------------------------- host side

        public static byte[] Pack()
        {
            var w = new Net.NetWriter(2 * 1024 * 1024);
            int count = 0;
            foreach (var f in Files) if (File.Exists(Path.Combine(SaveDir, f))) count++;
            w.U8((byte)count);
            foreach (var f in Files)
            {
                string p = Path.Combine(SaveDir, f);
                if (!File.Exists(p)) continue;
                byte[] data = File.ReadAllBytes(p);
                w.Str(f);
                w.U32((uint)data.Length);
                w.Bytes(data, 0, data.Length);
            }
            byte[] blob = new byte[w.Length];
            Buffer.BlockCopy(w.Buffer, 0, blob, 0, w.Length);
            return blob;
        }

        // ------------------------------------------------------------- client side

        /// <summary>Back up own save (once) and write the host's files in place.</summary>
        public static void Install(byte[] blob)
        {
            var r = new Net.NetReader(blob, blob.Length);
            int count = r.U8();
            var incoming = new Dictionary<string, byte[]>();
            for (int i = 0; i < count; i++)
            {
                string name = r.Str();
                int len = (int)r.U32();
                if (Array.IndexOf(Files, name) < 0) throw new Exception("unexpected save file " + name);
                incoming[name] = r.Bytes(len);
            }

            if (!RestorePending)
            {
                Directory.CreateDirectory(backupDir);
                foreach (var f in Files)
                {
                    string src = Path.Combine(SaveDir, f);
                    string dst = Path.Combine(backupDir, f);
                    if (File.Exists(dst)) File.Delete(dst);
                    if (File.Exists(src)) File.Copy(src, dst);
                }
                File.WriteAllText(MarkerPath, SaveDir); // restore goes back to this folder, whatever SaveDir is later
                Log.Info("Own save backed up to " + backupDir);
            }

            foreach (var f in Files)
            {
                string dst = Path.Combine(SaveDir, f);
                byte[] data;
                if (incoming.TryGetValue(f, out data)) File.WriteAllBytes(dst, data);
                else if (File.Exists(dst)) File.Delete(dst);
            }
            Log.Info("Host save installed (" + blob.Length + " bytes)");
        }

        /// <summary>Put the player's own save back. Safe to call any time; no-op without marker.</summary>
        public static void RestoreIfPending()
        {
            if (!RestorePending) return;
            try
            {
                string target = File.ReadAllText(MarkerPath).Trim();
                if (!Directory.Exists(target)) target = SaveDir; // older marker: a timestamp
                foreach (var f in Files)
                {
                    string src = Path.Combine(backupDir, f);
                    string dst = Path.Combine(target, f);
                    if (File.Exists(src)) File.Copy(src, dst, true);
                    else if (File.Exists(dst)) File.Delete(dst);
                }
                File.Delete(MarkerPath);
                Log.Info("Own save restored.");
            }
            catch (Exception e)
            {
                Log.Error("Save restore FAILED, backup kept in " + backupDir + ": " + e.Message);
            }
        }

        public static uint Crc32(byte[] data)
        {
            uint crc = 0xFFFFFFFF;
            for (int i = 0; i < data.Length; i++)
            {
                crc ^= data[i];
                for (int k = 0; k < 8; k++) crc = (crc >> 1) ^ (0xEDB88320u & (uint)-(int)(crc & 1));
            }
            return ~crc;
        }
    }
}
