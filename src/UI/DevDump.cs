using System;
using System.IO;
using System.Text;
using HutongGames.PlayMaker;
using UnityEngine;

namespace MSCCoop
{
    /// <summary>
    /// Writes every PlayMaker FSM (states + variables), global variables and physics objects to a
    /// text file. Used to find the FSMs that need syncing next (bolts, shop, doors, engine ...).
    /// </summary>
    static class DevDump
    {
        public static void Run(string dir)
        {
            string path = Path.Combine(dir, "world_dump.txt");
            try
            {
                var sb = new StringBuilder(4 * 1024 * 1024);
                sb.AppendLine("MSCCoop world dump " + DateTime.Now.ToString("o"));

                sb.AppendLine("== GLOBALS");
                var g = PlayMakerGlobals.Instance.Variables;
                foreach (var v in g.FloatVariables) sb.AppendLine("  float  " + v.Name + " = " + v.Value);
                foreach (var v in g.IntVariables) sb.AppendLine("  int    " + v.Name + " = " + v.Value);
                foreach (var v in g.BoolVariables) sb.AppendLine("  bool   " + v.Name + " = " + v.Value);
                foreach (var v in g.StringVariables) sb.AppendLine("  string " + v.Name + " = " + v.Value);
                foreach (var v in g.GameObjectVariables) sb.AppendLine("  go     " + v.Name + " = " + (v.Value != null ? v.Value.name : "null"));

                sb.AppendLine("== RIGIDBODIES");
                foreach (var rb in UnityEngine.Object.FindObjectsOfType<Rigidbody>())
                    sb.AppendLine("  [" + rb.gameObject.tag + "] " + Sync.ObjectSync.PathOf(rb.transform) +
                                  (rb.GetComponent("CarDynamics") != null ? "  (vehicle)" : "") +
                                  (rb.isKinematic ? "  kinematic" : ""));

                Sync.PlayerModel.DumpCandidates(sb);
                sb.AppendLine("== FSMS");
                int count = 0;
                foreach (var fsm in Resources.FindObjectsOfTypeAll<PlayMakerFSM>())
                {
                    if (fsm == null || fsm.gameObject == null || fsm.hideFlags != HideFlags.None) continue;
                    if (fsm.transform.root.gameObject.hideFlags != HideFlags.None) continue;
                    count++;
                    sb.Append(Sync.ObjectSync.PathOf(fsm.transform)).Append("  <").Append(fsm.FsmName).Append(">  active=")
                      .Append(fsm.gameObject.activeInHierarchy).Append(" state=").AppendLine(fsm.ActiveStateName);
                    var states = fsm.FsmStates;
                    if (states != null)
                    {
                        sb.Append("    states:");
                        foreach (var st in states) sb.Append(" [").Append(st.Name).Append(']');
                        sb.AppendLine();
                    }
                    var vars = fsm.FsmVariables;
                    foreach (var v in vars.FloatVariables) sb.AppendLine("    float  " + v.Name + " = " + v.Value);
                    foreach (var v in vars.IntVariables) sb.AppendLine("    int    " + v.Name + " = " + v.Value);
                    foreach (var v in vars.BoolVariables) sb.AppendLine("    bool   " + v.Name + " = " + v.Value);
                    foreach (var v in vars.StringVariables) sb.AppendLine("    string " + v.Name + " = " + v.Value);
                    foreach (var v in vars.GameObjectVariables) sb.AppendLine("    go     " + v.Name + " = " + (v.Value != null ? v.Value.name : "null"));
                }
                File.WriteAllText(path, sb.ToString());
                Log.Info("World dump: " + count + " FSMs -> " + path);
                try { MSCLoader.ModConsole.Print("[Coop] World dump written: " + path); } catch { }
            }
            catch (Exception e)
            {
                Log.Error("World dump failed: " + e.Message);
            }
        }
    }
}
