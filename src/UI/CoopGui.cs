using MSCCoop.Net;
using UnityEngine;

namespace MSCCoop
{
    static class CoopGui
    {
        static Rect window = new Rect(20, 20, 360, 10);
        static CoopRuntime rt;
        static string auditResult;

        public static void Draw(CoopRuntime runtime)
        {
            rt = runtime;
            if (rt.InGame) rt.Players.OnGUI();
            if (CanSaveQuit && rt.Saves.PauseMenuOpen) SaveQuitButton();
            if (!rt.ShowGui) return;
            window.height = 10; // auto-size
            window = GUILayout.Window(0x4D5343, window, Contents, "MSC Coop " + CoopRuntime.ModVersion + "  (F8)");
        }

        static void Contents(int id)
        {
            var net = rt.Net;
            if (rt.WreckMpLoaded) Red("WreckMP on myös ladattuna - käytä vain yhtä moninpelimodia.");
            GUILayout.Label("Tila: " + (string.IsNullOrEmpty(net.Status) ? "-" : net.Status));
            if (!string.IsNullOrEmpty(Log.LastError)) Red("Virhe: " + Log.LastError);

            if (!net.Active)
            {
                if (GUILayout.Button("Isännöi peli")) net.Host();
                GUILayout.Label("Liittyminen: hyväksy kaverin kutsu Steamissa tai valitse\n\"Join game\" kaverilistasta. Sinun pitää olla päävalikossa.");
                if (SaveSyncPending()) GUILayout.Label("Oma tallennus palautetaan automaattisesti.");
            }
            else
            {
                GUILayout.Label("Rooli: " + (net.IsHost ? "Host" : "Pelaaja (" + rt.Phase + ")"));
                if (net.IsHost && GUILayout.Button("Kutsu kavereita (Steam)")) net.Invite();
                if (net.IsHost && !rt.InGame) GUILayout.Label("Lataa peli - pelaajat voivat liittyä kun olet pelissä.");

                foreach (var p in net.Peers.Values)
                    GUILayout.Label("  " + p.Name + "  " + Mathf.RoundToInt(p.Rtt * 1000) + " ms" +
                                    (net.IsHost ? (p.Ready ? "  [pelissä]" : "  [liittyy]") : "  [host]"));

                var o = rt.Objs;
                GUILayout.Label("Objekteja: " + o.ById.Count + "   sitomatta: " + o.Unresolved + "   kloonattu: " + o.Spawned);
                GUILayout.Label("Korjauksia: " + o.Corrections + "   resync-pyyntöjä: " + o.ResyncRequests +
                                "   hylättyjä paketteja: " + o.RejectedPackets);
                var f = rt.Fsms;
                GUILayout.Label("FSM: lähetetty " + f.Sent + "  toistettu " + f.Applied + "  korjattu " + f.Fallbacks +
                                "  puuttuu " + f.Missing + "  rajoitettu " + f.Dropped);

                var fv = rt.FsmVars;
                GUILayout.Label("Tila-arvot: seurataan " + fv.VarsTracked + "  lähetetty " + fv.ValuesSent + "  vastaanotettu " + fv.ValuesApplied +
                                "  (" + (fv.BytesSent / 1024) + " kt)");
                GUILayout.Label("Autot: lähetetty " + rt.Vehicles.Sent + "  vastaanotettu " + rt.Vehicles.Received +
                                "   NPC:t: " + rt.Npcs.Tracked + " (lähetetty " + rt.Npcs.Sent + ", saatu " + rt.Npcs.Applied + ")");
                if (CanSaveQuit && GUILayout.Button(SaveQuitLabel)) rt.Saves.StartSaveQuit();
                if (GUILayout.Button("Lopeta sessio")) net.End("Lopetit session.");
            }

            GUILayout.Space(6);
            if (rt.InGame && GUILayout.Button("Dumppaa pelimaailma (kehittäjälle)"))
                DevDump.Run(rt.SettingsDir);
            if (rt.InGame && rt.Net.IsHost && rt.Net.Peers.Count > 0 && !rt.Audit.Busy &&
                GUILayout.Button("Vertaa maailmat pelaajan kanssa (kehittäjälle)"))
                rt.Audit.Begin("manual", res => auditResult = res.Summary + (res.Path != null ? "\n" + res.Path : ""));
            if (auditResult != null) GUILayout.Label(auditResult);

            GUI.DragWindow();
        }

        static bool CanSaveQuit
        {
            get { return rt.InGame && (rt.Net.IsHost || (rt.Net.IsClient && rt.Phase == ClientPhase.Playing)); }
        }

        static string SaveQuitLabel
        {
            get { return rt.Net.IsHost ? "Tallenna ja lopeta (kaikkien paikat talteen)" : "Tallenna ja lopeta (jatkat tästä kun liityt)"; }
        }

        static GUIStyle bigButton;

        /// <summary>Shown on top of the game's ESC menu while in a co-op session.</summary>
        static void SaveQuitButton()
        {
            if (bigButton == null) bigButton = new GUIStyle(GUI.skin.button) { fontSize = 18, fontStyle = FontStyle.Bold };
            var r = new Rect(Screen.width / 2f - 220, 16, 440, 44);
            if (rt.Saves.Busy) { GUI.Box(r, "Tallennetaan...", bigButton); return; }
            if (GUI.Button(r, "Co-op: " + SaveQuitLabel, bigButton)) rt.Saves.StartSaveQuit();
        }

        static bool SaveSyncPending() { return Sync.SaveSync.RestorePending; }

        static void Red(string text)
        {
            var c = GUI.color;
            GUI.color = new Color(1f, 0.45f, 0.4f);
            GUILayout.Label(text);
            GUI.color = c;
        }
    }
}
