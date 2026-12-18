using MSCCoop.Net;
using UnityEngine;

namespace MSCCoop
{
    static class CoopGui
    {
        static Rect window = new Rect(20, 20, 360, 10);
        static CoopRuntime rt;

        public static void Draw(CoopRuntime runtime)
        {
            rt = runtime;
            if (rt.InGame) rt.Players.OnGUI();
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
                if (GUILayout.Button("Lopeta sessio")) net.End("Lopetit session.");
            }

            GUILayout.Space(6);
            if (rt.InGame && GUILayout.Button("Dumppaa pelimaailma (kehittäjälle)"))
                DevDump.Run(rt.SettingsDir);

            GUI.DragWindow();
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
