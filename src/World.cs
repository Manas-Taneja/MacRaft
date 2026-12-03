// World module: host's shark on the client (visual copy, bites the client, spear hits go to the
// host), block health sync both ways, and session robustness (disconnect/reconnect, death).
// Messages (prefix WD_):
//   WD_S|x|y|z|qx|qy|qz|qw|stateHash|biting   host->client  shark pose (raft-local), 15 Hz
//   WD_W|inWater|x|y|z                        client->host  client player (raft-local), 10 Hz
//   WD_HIT|amount                             host->client  shark bit the client player
//   WD_SD|damage                              client->host  client hit the shark (spear)
//   WD_BH|type|x|y|z|health                   host->client  absolute block health
//   WD_BD|type|x|y|z|delta                    client->host  client-side health change (repair)
//   WD_T* / WD_R / WD_SIG / WD_DEAD           test only
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Net.Sockets;
using System.Reflection;
using System.Runtime.Serialization.Formatters.Binary;
using UnityEngine;

namespace CoopMod.Modules
{
    // Stands in for the host's shark on the client. The spear calls Entity.Damage on whatever it
    // hits; this forwards the damage to the host instead of applying it locally.
    public class CoopSharkProxy : Entity
    {
        public override void Damage(int damage)
        {
            CoopBehaviour c = CoopBehaviour.Instance;
            if (c == null || !c.Connected) return;
            c.Send("WD_SD|" + damage);
            CoopLog.Write("World: client hit the host's shark for " + damage);
        }
    }

    public static class World
    {
        const BindingFlags NP = BindingFlags.Instance | BindingFlags.NonPublic;
        static readonly FieldInfo EntHealth = typeof(Entity).GetField("health", NP);
        static readonly FieldInfo EntDead = typeof(Entity).GetField("isDead", NP);

        static CoopBehaviour C { get { return CoopBehaviour.Instance; } }
        static float Now { get { return Time.realtimeSinceStartup; } }

        // ---- shared ----
        static bool _wasConnected;
        static readonly Dictionary<Block, int> _lastHealth = new Dictionary<Block, int>();
        static float _nextPoll;

        // ---- host ----
        static GameObject _targetGo;          // inactive stand-in for the client player
        static PersonController _targetPc;
        static PlayerStats _targetStats;
        static bool _clientInWater;
        static Vector3 _clientLocal;
        static float _lastClientW;
        static int _clientWCount;
        static Shark _redirected;
        static float _nextSharkSend, _nextHitRead;

        // ---- client ----
        static GameObject _visual;
        static Animator _visualAnim;
        static bool _hasSharkTarget;
        static Vector3 _sharkLocal;
        static Quaternion _sharkRot = Quaternion.identity;
        static int _sharkHash;
        static float _lastSharkMsg;
        static int _sharkMsgCount;
        static float _nextWSend;
        static float _hitTotal;

        public static void Register()
        {
            CoopBehaviour.Updaters.Add(Update);
            CoopBehaviour.SceneResetters.Add(Reset);
            CoopBehaviour.SnapshotWriters.Add(OnSnapshot);
            CoopBehaviour.Handlers["WD_S"] = OnShark;
            CoopBehaviour.Handlers["WD_W"] = OnClientW;
            CoopBehaviour.Handlers["WD_HIT"] = OnHit;
            CoopBehaviour.Handlers["WD_SD"] = OnSharkDamage;
            CoopBehaviour.Handlers["WD_BH"] = OnBlockHealth;
            CoopBehaviour.Handlers["WD_BD"] = OnBlockDelta;
            CoopBehaviour.Handlers["WD_TSE"] = TOnTrackSample;
            CoopBehaviour.Handlers["WD_TBH"] = TOnHostBlockTest;
            CoopBehaviour.Handlers["WD_TRP"] = TOnRepairTest;
            CoopBehaviour.Handlers["WD_R"] = TOnResult;
            CoopBehaviour.Handlers["WD_SIG"] = TOnSig;
            CoopBehaviour.Handlers["WD_DEAD"] = TOnDead;
            CoopBehaviour.Tests.Add(Test);
        }

        static void Reset()
        {
            _lastHealth.Clear();
            if (_visual != null) UnityEngine.Object.Destroy(_visual);
            _visual = null; _visualAnim = null; _hasSharkTarget = false;
            if (_targetGo != null) UnityEngine.Object.Destroy(_targetGo);
            _targetGo = null; _targetPc = null; _targetStats = null; _redirected = null;
            _clientInWater = false;
        }

        static void OnSnapshot()
        {
            // The core snapshot carries block health; the shark pose follows on the next tick.
            _nextSharkSend = 0f;
            _clientInWater = false;
        }

        static void Update()
        {
            CoopBehaviour c = C;
            bool conn = c.Connected && c.PeerReady;
            if (conn != _wasConnected)
            {
                _wasConnected = conn;
                CoopLog.Write("World: peer " + (conn ? "joined" : "gone") + ", resetting shark state");
                _clientInWater = false; _hasSharkTarget = false;
            }
            PollBlockHealth();
            if (c.IsHost) HostUpdate(); else if (c.IsClient) ClientUpdate();
        }

        // ================= block health =================

        static void PollBlockHealth()
        {
            if (Now < _nextPoll) return;
            _nextPoll = Now + 0.2f;
            BlockPlacer placer = C.Placer();
            if (placer == null) return;
            bool send = C.WorldSynced;
            List<Block> dead = null;
            foreach (KeyValuePair<Block, int> kv in _lastHealth) if (kv.Key == null) { if (dead == null) dead = new List<Block>(); dead.Add(kv.Key); }
            if (dead != null) foreach (Block b in dead) _lastHealth.Remove(b);
            foreach (Block b in placer.allPlacedBlocks)
            {
                if (b == null) continue;
                int last;
                if (!_lastHealth.TryGetValue(b, out last)) { _lastHealth[b] = b.health; continue; }
                if (last == b.health) continue;
                _lastHealth[b] = b.health;
                if (!send) continue;
                if (C.IsHost) C.Send("WD_BH|" + CoopBehaviour.BlockKey(b) + "|" + b.health);
                else C.Send("WD_BD|" + CoopBehaviour.BlockKey(b) + "|" + (b.health - last));
            }
        }

        static void OnBlockHealth(string[] f)
        {
            if (!C.LocalReady) return;
            Block b = C.FindBlock(f, 1);
            if (b == null) return;
            b.health = Fmt.Pi(f[5]);
            _lastHealth[b] = b.health;
        }

        static void OnBlockDelta(string[] f)
        {
            if (!C.LocalReady || !C.IsHost) return;
            Block b = C.FindBlock(f, 1);
            if (b == null) return;
            // Host is authoritative: apply the delta, never remove (removal is the core's job).
            // _lastHealth is left alone so the next poll echoes the result to the client.
            b.health = Mathf.Clamp(b.health + Fmt.Pi(f[5]), 1, b.maxHealth);
        }

        // ================= shark: host =================

        static Shark HostShark()
        {
            foreach (Shark s in UnityEngine.Object.FindObjectsOfType<Shark>())
                if (!(bool)EntDead.GetValue(s)) return s;
            return null;
        }

        static void EnsureTarget()
        {
            if (_targetGo != null) return;
            _targetGo = new GameObject("CoopSharkTarget");
            // Inactive: FindObjectOfType never returns it (PlayerStats' death flow and a new
            // shark's Start look up the PersonController that way), and its Update never runs.
            _targetGo.SetActive(false);
            _targetPc = _targetGo.AddComponent<PersonController>();
            _targetStats = _targetGo.AddComponent<PlayerStats>();
            _targetStats.Health = 100f;
        }

        static void HostUpdate()
        {
            Shark s = HostShark();
            Transform raft = C.Raft();
            bool conn = C.Connected && C.PeerReady;
            if (s != null && conn && Now >= _nextSharkSend)
            {
                _nextSharkSend = Now + 1f / 15f;
                Vector3 lp = raft.InverseTransformPoint(s.transform.position);
                Quaternion lq = Quaternion.Inverse(raft.rotation) * s.transform.rotation;
                int hash = s.animator != null ? s.animator.GetCurrentAnimatorStateInfo(0).fullPathHash : 0;
                bool biting = s.animator != null && s.animator.GetBool("BitingPlayer");
                C.Send("WD_S|" + CoopBehaviour.F3(lp) + "|" + Fmt.F(lq.x) + "|" + Fmt.F(lq.y) + "|" + Fmt.F(lq.z) + "|" + Fmt.F(lq.w) + "|" + hash + "|" + (biting ? 1 : 0));
            }

            // Whom does the shark chase? The game's Shark only knows one PersonController (its
            // private `player`). Point it at a stand-in for the client while the client is in the
            // water and is the better target; the game's own chase/bite code then runs unchanged.
            bool clientValid = conn && _clientInWater && Now - _lastClientW < 2f;
            if (clientValid) EnsureTarget();
            if (_targetGo != null)
            {
                _targetGo.transform.position = raft.TransformPoint(_clientLocal);
                _targetPc.inWater = clientValid;
            }
            if (_redirected != null && _redirected != s) { RestorePlayer(_redirected); _redirected = null; }
            if (s != null)
            {
                PersonController real = UnityEngine.Object.FindObjectOfType<PersonController>();
                bool useClient = false;
                if (clientValid)
                {
                    float dc = Vector3.Distance(s.transform.position, _targetGo.transform.position);
                    useClient = real == null || !real.inWater || dc < Vector3.Distance(s.transform.position, real.transform.position);
                }
                if (useClient) { if (_redirected != s) { Refl.Set(s, "player", _targetPc); _redirected = s; } }
                else if (_redirected == s) { RestorePlayer(s); _redirected = null; }
            }
            // Bites on the stand-in land in its PlayerStats; forward them to the client.
            if (_targetStats != null && Now >= _nextHitRead)
            {
                _nextHitRead = Now + 0.1f;
                float dmg = 100f - _targetStats.Health;
                _targetStats.Health = 100f;
                if (dmg > 0.001f && conn)
                {
                    C.Send("WD_HIT|" + Fmt.F(dmg));
                    _hostBiteTotal += dmg;
                }
            }
            if (C.TestMode) HostTestUpdate(s);
        }

        static void RestorePlayer(Shark s)
        {
            if (s == null) return;
            Refl.Set(s, "player", UnityEngine.Object.FindObjectOfType<PersonController>());
        }

        static void OnClientW(string[] f)
        {
            _clientInWater = f[1] == "1";
            _clientLocal = CoopBehaviour.P3(f, 2);
            _lastClientW = Now;
            _clientWCount++;
        }

        static void OnSharkDamage(string[] f)
        {
            if (!C.IsHost) return;
            Shark s = HostShark();
            if (s == null) { CoopLog.Write("World: client spear hit, but no live shark"); return; }
            int before = (int)EntHealth.GetValue(s);
            s.Damage(Fmt.Pi(f[1]));
            int after = (int)EntHealth.GetValue(s);
            CoopLog.Write("World: client spear hit applied to host shark health " + before + " -> " + after);
            if (C.TestMode && !_res.ContainsKey("spear")) Result("spear", after < before, before + "->" + after);
        }

        // ================= shark: client =================

        static void OnShark(string[] f)
        {
            _sharkLocal = CoopBehaviour.P3(f, 1);
            _sharkRot = new Quaternion(Fmt.P(f[4]), Fmt.P(f[5]), Fmt.P(f[6]), Fmt.P(f[7]));
            _sharkHash = Fmt.Pi(f[8]);
            bool biting = f[9] == "1";
            _hasSharkTarget = true;
            _lastSharkMsg = Now;
            _sharkMsgCount++;
            if (_visualAnim != null && _visual.activeSelf) _visualAnim.SetBool("BitingPlayer", biting);
        }

        static void OnHit(string[] f)
        {
            PlayerStats ps = GameManager.singleton != null ? GameManager.singleton.playerStats : null;
            if (ps == null || GameManager.GameOver) return;
            float a = Fmt.P(f[1]);
            ps.AddHealth(-a);
            _hitTotal += a;
        }

        static void EnsureVisual()
        {
            if (_visual != null) return;
            Shark src = null;
            foreach (Shark s in Resources.FindObjectsOfTypeAll<Shark>()) if (s.gameObject.scene.IsValid()) { src = s; break; }
            if (src == null) return;
            GameObject go = UnityEngine.Object.Instantiate(src.gameObject);
            go.name = "CoopHostShark";
            go.transform.SetParent(null);
            // Strip the AI before it can Start; the core disables every Shark on the client.
            foreach (Shark s in go.GetComponentsInChildren<Shark>(true)) UnityEngine.Object.DestroyImmediate(s);
            foreach (Rigidbody rb in go.GetComponentsInChildren<Rigidbody>(true)) rb.isKinematic = true;
            go.AddComponent<CoopSharkProxy>();
            go.SetActive(true);
            _visual = go;
            _visualAnim = go.GetComponentInChildren<Animator>(true);
            List<string> comps = new List<string>();
            foreach (Component c in go.GetComponentsInChildren<Component>(true)) if (!(c is Transform)) comps.Add(c.GetType().Name);
            CoopLog.Write("World: client shark visual created (" + string.Join(",", comps.ToArray()) + ")");
        }

        static void ClientUpdate()
        {
            Transform raft = C.Raft();
            bool live = _hasSharkTarget && C.Connected && Now - _lastSharkMsg < 2f;
            if (live) EnsureVisual();
            if (_visual != null)
            {
                if (_visual.activeSelf != live) _visual.SetActive(live);
                if (live)
                {
                    Transform t = _visual.transform;
                    Vector3 wp = raft.TransformPoint(_sharkLocal);
                    Quaternion wq = raft.rotation * _sharkRot;
                    float k = Mathf.Clamp01(Time.unscaledDeltaTime * 15f);
                    t.position = (t.position - wp).sqrMagnitude > 25f ? wp : Vector3.Lerp(t.position, wp, k);
                    t.rotation = Quaternion.Slerp(t.rotation, wq, k);
                    if (_visualAnim != null && _sharkHash != 0 && _visualAnim.GetCurrentAnimatorStateInfo(0).fullPathHash != _sharkHash
                        && !_visualAnim.IsInTransition(0))
                        _visualAnim.Play(_sharkHash, 0);
                }
            }
            if (C.Connected && C.PeerReady && Now >= _nextWSend)
            {
                _nextWSend = Now + 0.1f;
                Transform pt = GameManager.singleton.player.transform;
                PersonController pc = pt.GetComponent<PersonController>();
                bool inWater = pc != null && pc.inWater && !GameManager.GameOver;
                C.Send("WD_W|" + (inWater ? 1 : 0) + "|" + CoopBehaviour.F3(raft.InverseTransformPoint(pt.position)));
            }
            if (C.TestMode) ClientTestUpdate();
        }

        // ================= test =================
        // Checks (owner side in brackets): track[host] bite[client] spear[host] bhost[client]
        // brepair[host] resync[client] death[host] save[client]. Each side relays its results.

        static readonly string[] Checks = { "track", "bite", "spear", "bhost", "brepair", "resync", "death", "save" };
        static readonly Dictionary<string, bool> _res = new Dictionary<string, bool>();
        static readonly Dictionary<string, string> _resInfo = new Dictionary<string, string>();
        static float _t0 = -1f;
        static bool _done;
        static float _hostBiteTotal;

        static void Result(string name, bool ok, string info)
        {
            if (_res.ContainsKey(name)) return;
            _res[name] = ok; _resInfo[name] = info;
            CoopLog.Write("World test " + name + " " + (ok ? "ok" : "FAILED") + " " + info);
            C.Send("WD_R|" + name + "|" + (ok ? 1 : 0) + "|" + info.Replace('|', '/'));
        }

        static void TOnResult(string[] f)
        {
            if (_res.ContainsKey(f[1])) return;
            _res[f[1]] = f[2] == "1"; _resInfo[f[1]] = f.Length > 3 ? f[3] : "";
            CoopLog.Write("World test peer result " + f[1] + "=" + f[2] + " " + _resInfo[f[1]]);
        }

        static bool Test(float coreT)
        {
            if (_done) return true;
            if (_t0 < 0f) { _t0 = Now; CoopLog.Write("World test start"); }
            float t = Now - _t0;
            foreach (KeyValuePair<string, bool> kv in _res)
                if (!kv.Value) { _done = true; CoopLog.Write("TEST World FAIL " + kv.Key + " " + _resInfo[kv.Key]); return true; }
            bool all = true;
            foreach (string n in Checks) if (!_res.ContainsKey(n)) { all = false; break; }
            if (all)
            {
                _done = true;
                List<string> parts = new List<string>();
                foreach (string n in Checks) parts.Add(n + "(" + _resInfo[n] + ")");
                CoopLog.Write("TEST World PASS role=" + (C.IsHost ? "host" : "client") + " " + string.Join(" ", parts.ToArray()));
                return true;
            }
            if (t > 150f)
            {
                _done = true;
                List<string> miss = new List<string>();
                foreach (string n in Checks) if (!_res.ContainsKey(n)) miss.Add(n);
                CoopLog.Write("TEST World FAIL timeout, missing " + string.Join(",", miss.ToArray()));
                return true;
            }
            return false;
        }

        // ---- host test ----
        static readonly List<float> _trackD = new List<float>();
        static float _nextSharkMove;
        static Block _testBlock;
        static int _repairExpect = -1;
        static float _repairSince;
        static bool _sawDisconnect, _offlineDamageDone;
        static float _resyncSince = -1f;
        static float _deadAt = -1f;
        static int _wAtDeath;

        static void TOnTrackSample(string[] f)
        {
            Shark s = HostShark();
            if (s == null || _res.ContainsKey("track")) return;
            Vector3 mine = C.Raft().InverseTransformPoint(s.transform.position);
            _trackD.Add(Vector3.Distance(mine, CoopBehaviour.P3(f, 1)));
            if (_trackD.Count >= 12)
            {
                List<float> d = new List<float>(_trackD); d.Sort();
                float med = d[d.Count / 2], max = d[d.Count - 1];
                Result("track", med < 2f, "median=" + Fmt.F(med) + "m max=" + Fmt.F(max) + "m n=" + d.Count);
            }
        }

        static void HostTestUpdate(Shark s)
        {
            if (_t0 < 0f) return;
            // bite: bring the shark to the client in the water; the game's Shark.Update does the rest.
            if (!_res.ContainsKey("bite") && _res.ContainsKey("track") && _clientInWater && s != null && _redirected == s
                && _hostBiteTotal < 2f && Now >= _nextSharkMove)
            {
                _nextSharkMove = Now + 0.5f;
                if ((bool)Refl.GetAny(s, "eating")) s.StopBiting();
                Vector3 p = _targetGo.transform.position;
                Vector3 off = s.transform.position - p; off.y = 0f;
                off = off.sqrMagnitude < 0.01f ? Vector3.forward : off.normalized;
                s.transform.position = p + off * 2f + Vector3.down * 0.5f;
                CoopLog.Write("World test: moved host shark next to the client (bitten so far " + Fmt.F(_hostBiteTotal) + ")");
            }
            // block damage on host, after the spear check
            if (_res.ContainsKey("spear") && _testBlock == null && !_res.ContainsKey("bhost"))
            {
                _testBlock = PickBlock();
                if (_testBlock != null)
                {
                    bool destroyed = false;
                    _testBlock.Damage(25, ref destroyed);
                    CoopLog.Write("World test: host Block.Damage(25) -> " + _testBlock.health + " on " + CoopBehaviour.BlockKey(_testBlock));
                    C.Send("WD_TBH|" + CoopBehaviour.BlockKey(_testBlock) + "|" + _testBlock.health);
                }
                else Result("bhost", false, "no block to damage");
            }
            if (_repairExpect >= 0 && !_res.ContainsKey("brepair"))
            {
                if (_testBlock != null && _testBlock.health == _repairExpect) Result("brepair", true, "host health " + _testBlock.health);
                else if (Now - _repairSince > 4f) Result("brepair", false, "host health " + (_testBlock != null ? _testBlock.health.ToString() : "gone") + " want " + _repairExpect);
            }
            // disconnect: keep playing while the client is gone, then compare after the resync.
            if (_res.ContainsKey("brepair") && !C.Connected && !_sawDisconnect)
            {
                _sawDisconnect = true;
                CoopLog.Write("World test: host sees client disconnected, keeps playing (timeScale=" + Time.timeScale + ")");
            }
            if (_sawDisconnect && !_offlineDamageDone && !C.Connected)
            {
                _offlineDamageDone = true;
                Block b = PickBlock();
                if (b != null) { bool d = false; b.Damage(10, ref d); CoopLog.Write("World test: host damaged a block while alone -> " + b.health); }
            }
            if (_sawDisconnect && C.WorldSynced && !_res.ContainsKey("resync"))
            {
                if (_resyncSince < 0f) _resyncSince = Now;
                else if (Now - _resyncSince > 3f && _resyncSince > 0f)
                {
                    int n; string sig = Sig(out n);
                    C.Send("WD_SIG|" + sig + "|" + n);
                    CoopLog.Write("World test: host sig sent " + sig + " blocks=" + n);
                    _resyncSince = 0.0001f - 1e9f; // sent once
                }
            }
            if (_deadAt > 0f && !_res.ContainsKey("death") && Now - _deadAt > 4f)
            {
                int beats = _clientWCount - _wAtDeath;
                bool ok = C.Connected && C.PeerReady && beats >= 20 && Time.timeScale > 0f && !GameManager.GameOver;
                Result("death", ok, "client heartbeats after death=" + beats + " hostTimeScale=" + Time.timeScale);
            }
        }

        static Block PickBlock()
        {
            Block best = null;
            foreach (Block b in C.Placer().allPlacedBlocks)
                if (b != null && b.type == BlockType.Foundation && b.health > 40 && (best == null || b.health > best.health)) best = b;
            return best;
        }

        static string Sig(out int n)
        {
            List<string> items = new List<string>();
            foreach (Block b in C.Placer().allPlacedBlocks)
            {
                if (b == null) continue;
                Vector3 p = b.transform.localPosition;
                items.Add(string.Format(CultureInfo.InvariantCulture, "{0}@{1:F1},{2:F1},{3:F1}:{4}", (int)b.type, p.x, p.y, p.z, b.health));
            }
            items.Sort(StringComparer.Ordinal);
            n = items.Count;
            uint h = 2166136261;
            foreach (char ch in string.Join(";", items.ToArray())) { h ^= ch; h *= 16777619; }
            return h.ToString("x8");
        }

        static void TOnRepairTest(string[] f)
        {
            _testBlock = C.FindBlock(f, 1);
            _repairExpect = Fmt.Pi(f[5]);
            _repairSince = Now;
        }

        static void TOnDead(string[] f)
        {
            _deadAt = Now; _wAtDeath = _clientWCount;
            CoopLog.Write("World test: client reports it died (GameOver)");
        }

        // ---- client test ----
        static float _nextSample;
        static int _samples;
        static float _biteStart = -1f, _nextTeleport;
        static float _h0;
        static Vector3 _homeLocal;
        static bool _speared;
        static string[] _bhKey; static int _bhExpect = -1; static float _bhSince;
        static bool _repairSent, _closed;
        static float _closeAt = -1f;
        static int _sharkMsgsAtClose;
        static bool _died, _loggedDeath;
        static float _diedAt;

        static void TOnHostBlockTest(string[] f)
        {
            _bhKey = f; _bhExpect = Fmt.Pi(f[5]); _bhSince = Now;
        }

        static void TOnSig(string[] f)
        {
            int n; string mine = Sig(out n);
            int after = _sharkMsgCount - _sharkMsgsAtClose;
            bool ok = mine == f[1] && after > 5 && _visual != null && _visual.activeSelf;
            Result("resync", ok, "host=" + f[1] + "/" + f[2] + " client=" + mine + "/" + n + " sharkMsgsAfterReconnect=" + after);
        }

        static void ClientTestUpdate()
        {
            if (_t0 < 0f) return;
            float t = Now - _t0;
            Transform raft = C.Raft();
            Transform pt = GameManager.singleton.player.transform;
            // track: report where the visual shark is
            if (t > 3f && _visual != null && _visual.activeSelf && _samples < 30 && !_res.ContainsKey("track") && Now >= _nextSample)
            {
                _nextSample = Now + 0.25f; _samples++;
                C.Send("WD_TSE|" + CoopBehaviour.F3(raft.InverseTransformPoint(_visual.transform.position)));
            }
            // bite: jump into the water next to the raft and wait for the host's shark
            if (_res.ContainsKey("track") && !_res.ContainsKey("bite"))
            {
                PlayerStats ps = GameManager.singleton.playerStats;
                if (_biteStart < 0f)
                {
                    _biteStart = Now; _h0 = ps.Health; _homeLocal = raft.InverseTransformPoint(pt.position);
                    CoopLog.Write("World test: client jumping into the water, health " + Fmt.F(_h0));
                }
                if (Now >= _nextTeleport)
                {
                    _nextTeleport = Now + 0.5f;
                    GameObject water = GameObject.FindWithTag("Water");
                    float wy = water != null ? water.transform.position.y : raft.position.y - 1f;
                    Vector3 p = raft.position + raft.right * 9f; p.y = wy + 0.6f;
                    if ((pt.position - p).sqrMagnitude > 4f) pt.position = p;
                    PersonController pc = pt.GetComponent<PersonController>();
                    if (Now - _biteStart > 2f && Now - _biteStart < 2.6f) CoopLog.Write("World test: client inWater=" + (pc != null && pc.inWater) + " at " + pt.position + " waterY=" + Fmt.F(wy));
                }
                if (_hitTotal > 0.5f && ps.Health < _h0 - 0.5f)
                {
                    pt.position = raft.TransformPoint(_homeLocal);
                    Result("bite", true, "health " + Fmt.F(_h0) + "->" + Fmt.F(ps.Health) + " hostBites=" + Fmt.F(_hitTotal));
                }
                else if (Now - _biteStart > 30f)
                {
                    pt.position = raft.TransformPoint(_homeLocal);
                    Result("bite", false, "no bite, health " + Fmt.F(ps.Health) + " hits=" + Fmt.F(_hitTotal));
                }
            }
            // spear: what Spear.OnWeaponUse does on a hit: GetComponentInParent<Entity>().Damage(damage)
            if (_res.ContainsKey("bite") && !_speared && _visual != null)
            {
                _speared = true;
                Collider col = _visual.GetComponentInChildren<Collider>();
                Entity e = col != null ? col.transform.GetComponentInParent<Entity>() : _visual.GetComponent<Entity>();
                int dmg = 7;
                foreach (Spear sp in Resources.FindObjectsOfTypeAll<Spear>()) { dmg = sp.damage; break; }
                CoopLog.Write("World test: client spears the shark via " + (col != null ? "collider " + col.name : "no collider") + " dmg=" + dmg);
                if (e != null) e.Damage(dmg); else Result("spear", false, "no Entity on the shark visual");
            }
            // host block damage arrives; then repair it with the hammer
            if (_bhExpect >= 0 && !_res.ContainsKey("bhost"))
            {
                Block b = C.FindBlock(_bhKey, 1);
                if (b != null && b.health == _bhExpect) Result("bhost", true, "client health " + b.health);
                else if (Now - _bhSince > 3f) Result("bhost", false, "client health " + (b != null ? b.health.ToString() : "none") + " want " + _bhExpect);
            }
            if (_res.ContainsKey("bhost") && !_repairSent)
            {
                _repairSent = true;
                Block b = C.FindBlock(_bhKey, 1);
                int before = b.health;
                Hammer hm = null;
                foreach (Hammer h in Resources.FindObjectsOfTypeAll<Hammer>()) if (h.gameObject.scene.IsValid()) { hm = h; break; }
                if (hm != null)
                {
                    PlayerInventory.Singleton.AddItem(ItemIndex.Plank, 1);
                    Refl.Set(hm, "aimedAtBlock", b);
                    hm.OnHammerHit();
                }
                if (b.health == before) b.Repair(15);
                CoopLog.Write("World test: client repaired via " + (hm != null ? "Hammer.OnHammerHit" : "Block.Repair") + " " + before + " -> " + b.health);
                C.Send("WD_TRP|" + CoopBehaviour.BlockKey(b) + "|" + b.health);
            }
            // disconnect: drop the socket; the core's client loop reconnects and gets a new snapshot
            if (_res.ContainsKey("brepair") && !_closed)
            {
                if (_closeAt < 0f) _closeAt = Now + 1f;
                else if (Now >= _closeAt)
                {
                    _closed = true;
                    _sharkMsgsAtClose = _sharkMsgCount;
                    TcpClient tc = Refl.GetAny(C, "_client") as TcpClient;
                    CoopLog.Write("World test: client closing its connection");
                    if (tc != null) tc.Close();
                }
            }
            // save: the joiner's save is a normal RGD file and loads back (as single-player would)
            if (_res.ContainsKey("resync") && !_res.ContainsKey("save")) SaveCheck();
            // death: the client dies through PlayerStats; the host must keep its session
            if (_res.ContainsKey("save") && !_died)
            {
                _died = true; _diedAt = Now;
                C.Send("WD_DEAD");
                CoopLog.Write("World test: client player dies (AddHealth -1000)");
                GameManager.singleton.playerStats.AddHealth(-1000f);
            }
            if (_died && !_loggedDeath && Now - _diedAt > 1f)
            {
                _loggedDeath = true;
                CoopLog.Write("World test: client after death GameOver=" + GameManager.GameOver + " timeScale=" + Time.timeScale + " connected=" + C.Connected);
            }
        }

        static void SaveCheck()
        {
            SaveAndLoad sl = SingletonGeneric<SaveAndLoad>.Singleton;
            string keep = GameManager.CurrentGameFileName;
            string name = "coopworld-selftest-" + System.Diagnostics.Process.GetCurrentProcess().Id + ".rgd";
            string path = sl.Path + name;
            try
            {
                GameManager.CurrentGameFileName = name;
                sl.Save();
                RGD_Game g;
                using (FileStream fs = File.Open(path, FileMode.Open)) g = new BinaryFormatter().Deserialize(fs) as RGD_Game;
                int n = C.Placer().allPlacedBlocks.Count;
                int saved = g != null ? g.blocks.Count : -1;
                Result("save", g != null && saved == n, "joinerFile=" + keep + " savedBlocks=" + saved + " live=" + n);
            }
            catch (Exception e) { Result("save", false, e.GetType().Name + ": " + e.Message); }
            finally
            {
                GameManager.CurrentGameFileName = keep;
                try { if (File.Exists(path)) File.Delete(path); } catch { }
            }
        }
    }
}
