// Items module: shared floating debris and dropped items.
//
// Host is authoritative for floating items (PlankSpawner children). The client's spawner is
// turned off (spawnIntervalSec = huge) and anything it spawned locally is returned to the pool.
// Every item gets a network id (host: even, client: odd). Messages ("IT_" prefix):
//   IT_S|id|spawner|itemIndex|lx|ly|lz|qx|qy|qz|qw     host -> client: floating item spawned (raft-local pose)
//   IT_D|id|itemIndex|amount|lx|ly|lz                   either way: a player dropped an item on the raft
//   IT_P|id,x,y,z;id,x,y,z...                           owner -> other: raft-local position correction
//   IT_X|id|take|del                                    either way: item picked up (take) or despawned (del)
//   IT_CLEAR                                            host -> client before the item snapshot
//   IT_TQ / IT_TA / IT_T1 / IT_T2 / IT_T3               test bot only
// Motion: the remote copy is parented to the same PlankSpawner, which moves it exactly like the
// host's copy; the host sends raft-local corrections every second (applied smoothly).
// Pickup: first-come. Whoever picks it up (Pickup.PickupItem hook, or the item entering an
// ItemCollector = hook/net) removes it locally at once, keeps the inventory item, and sends IT_X.
// The other side removes its copy without granting anything. If both pick the same item within
// one round trip, both get it (logged as "IT race").
using System;
using System.Collections.Generic;
using System.Globalization;
using UnityEngine;

namespace CoopMod.Modules
{
    public static class ItemsHooks
    {
        // Pickup.PickupItem(PickupItem) prefix: the item is about to go back to the pool as a pickup.
        public static void PrePickup(Pickup self, PickupItem pickup)
        {
            try { if (pickup != null && pickup.canBePickedUp) Items.Taken.Add(pickup.gameObject.GetInstanceID()); }
            catch (Exception e) { CoopLog.Write("Items.PrePickup failed: " + e); }
        }

        // WaterItemRemover.OnTriggerEnter(Collider) prefix: the item is about to despawn.
        public static void PreWaterRemove(WaterItemRemover self, Collider other)
        {
            try { if (other != null) Items.Despawned.Add(other.gameObject.GetInstanceID()); }
            catch (Exception e) { CoopLog.Write("Items.PreWaterRemove failed: " + e); }
        }
    }

    public static class Items
    {
        class Tracked
        {
            public int Id;
            public GameObject Go;
            public ItemIndex PoolIndex;
            public Transform Parent;      // expected parent; a change means it left the world
            public bool Drop;
            public bool Mine;             // I send position corrections for it
            public bool Kinematic;        // remote drop made kinematic; restore on removal
            public Vector3 Corr;          // pending world-space correction
            public float Born;
        }

        public static readonly HashSet<int> Taken = new HashSet<int>();
        public static readonly HashSet<int> Despawned = new HashSet<int>();

        static readonly Dictionary<int, Tracked> _byId = new Dictionary<int, Tracked>();
        static readonly Dictionary<int, Tracked> _byGo = new Dictionary<int, Tracked>();
        static int _nextId;
        static List<PlankSpawner> _spawners;
        static float _nextCorr, _nextDropCorr, _nextLog;
        static bool _suppressLogged;

        static CoopBehaviour C { get { return CoopBehaviour.Instance; } }
        static string F(float v) { return Fmt.F(v); }

        public static void Register()
        {
            CoopBehaviour.Handlers["IT_S"] = OnSpawn;
            CoopBehaviour.Handlers["IT_D"] = OnDrop;
            CoopBehaviour.Handlers["IT_P"] = OnPos;
            CoopBehaviour.Handlers["IT_X"] = OnRemove;
            CoopBehaviour.Handlers["IT_CLEAR"] = f => { if (C.LocalReady) ClearRemote(); };
            CoopBehaviour.Handlers["IT_TQ"] = OnTestQuery;
            CoopBehaviour.Handlers["IT_TA"] = f => _tA = f;
            CoopBehaviour.Handlers["IT_T1"] = f => _t1 = f;
            CoopBehaviour.Handlers["IT_T2"] = f => _t2 = f;
            CoopBehaviour.Handlers["IT_T3"] = f => _t3 = f;
            CoopBehaviour.Updaters.Add(Update);
            CoopBehaviour.SnapshotWriters.Add(SendSnapshot);
            CoopBehaviour.SceneResetters.Add(Reset);
            CoopBehaviour.Tests.Add(Test);
        }

        static void Reset()
        {
            _byId.Clear(); _byGo.Clear(); Taken.Clear(); Despawned.Clear(); _spawners = null; _suppressLogged = false;
        }

        static int NewId() { _nextId++; return _nextId * 2 + (C.IsHost ? 0 : 1); }

        static List<PlankSpawner> Spawners()
        {
            if (_spawners == null || _spawners.Exists(s => s == null))
            {
                _spawners = new List<PlankSpawner>(UnityEngine.Object.FindObjectsOfType<PlankSpawner>());
                _spawners.Sort((a, b) => a.transform.position.x != b.transform.position.x ? a.transform.position.x.CompareTo(b.transform.position.x) : a.transform.position.z.CompareTo(b.transform.position.z));
            }
            return _spawners;
        }

        static void Add(Tracked t) { _byId[t.Id] = t; _byGo[t.Go.GetInstanceID()] = t; }
        static void Forget(Tracked t)
        {
            _byId.Remove(t.Id); _byGo.Remove(t.Go.GetInstanceID());
            if (t.Kinematic) { Rigidbody rb = t.Go.GetComponent<Rigidbody>(); if (rb != null) rb.isKinematic = false; t.Kinematic = false; }
        }

        static void ReturnToPool(Tracked t)
        {
            Forget(t);
            Collider col = t.Go.GetComponent<Collider>();
            if (col != null) col.enabled = true;
            PoolManager.singleton.ReturnToPool(t.PoolIndex, t.Go);
        }

        static bool ShouldSend { get { return C.Connected && C.PeerReady; } }

        // ---------------- per frame ----------------

        static void Update()
        {
            if (PoolManager.singleton == null) return;
            Transform raft = C.Raft();
            ScanRemovals();
            Taken.Clear(); Despawned.Clear();
            ScanSpawners();
            ScanDrops(raft);
            ApplyCorrections();
            SendCorrections(raft);
            if (Time.time >= _nextLog)
            {
                _nextLog = Time.time + 10f;
                int fl = 0; foreach (Tracked t in _byId.Values) if (!t.Drop) fl++;
                CoopLog.Write("IT state tracked=" + _byId.Count + " floating=" + fl);
            }
        }

        static void ScanRemovals()
        {
            List<Tracked> gone = null;
            foreach (Tracked t in _byId.Values)
            {
                int gid = t.Go == null ? 0 : t.Go.GetInstanceID();
                if (t.Go == null || !t.Go.activeInHierarchy || t.Go.transform.parent != t.Parent || Taken.Contains(gid) || Despawned.Contains(gid))
                    (gone ?? (gone = new List<Tracked>())).Add(t);
            }
            if (gone == null) return;
            foreach (Tracked t in gone)
            {
                if (t.Go == null) { _byId.Remove(t.Id); continue; }
                int gid = t.Go.GetInstanceID();
                bool inCollector = t.Go.activeInHierarchy && t.Go.transform.parent != null && t.Go.transform.parent.GetComponent<ItemCollector>() != null;
                bool taken = (Taken.Contains(gid) || inCollector) && !Despawned.Contains(gid);
                Forget(t);
                if (taken)
                {
                    if (ShouldSend) C.Send("IT_X|" + t.Id + "|take");
                    CoopLog.Write("IT local take id=" + t.Id + " (" + t.PoolIndex + (inCollector ? ", collector" : ", hand") + ")");
                }
                else if (C.IsHost && ShouldSend) C.Send("IT_X|" + t.Id + "|del");
            }
        }

        static void ScanSpawners()
        {
            List<PlankSpawner> sp = Spawners();
            for (int si = 0; si < sp.Count; si++)
            {
                PlankSpawner s = sp[si];
                if (C.IsClient)
                {
                    s.spawnIntervalSec = 1e9f;
                    Refl.Set(s, "spawnTimer", 0f);
                    if (!_suppressLogged) { _suppressLogged = true; CoopLog.Write("IT client: local PlankSpawner disabled (host owns floating items), spawners=" + sp.Count); }
                }
                Transform st = s.transform;
                for (int i = st.childCount - 1; i >= 0; i--)
                {
                    Transform ch = st.GetChild(i);
                    if (!ch.gameObject.activeInHierarchy || _byGo.ContainsKey(ch.gameObject.GetInstanceID())) continue;
                    PickupItem pi = ch.GetComponent<PickupItem>();
                    if (pi == null || pi.iItem == null) continue;
                    if (C.IsClient)
                    {
                        PoolManager.singleton.ReturnToPool(pi.iItem.index, ch.gameObject); // left over from before the spawner was disabled
                        continue;
                    }
                    Tracked t = new Tracked { Id = NewId(), Go = ch.gameObject, PoolIndex = pi.iItem.index, Parent = st, Mine = true, Born = Time.time };
                    Add(t);
                    if (ShouldSend) C.Send(SpawnLine(t, si));
                }
            }
        }

        static string SpawnLine(Tracked t, int si)
        {
            Transform raft = C.Raft();
            Vector3 lp = raft.InverseTransformPoint(t.Go.transform.position);
            Quaternion q = Quaternion.Inverse(raft.rotation) * t.Go.transform.rotation;
            return "IT_S|" + t.Id + "|" + si + "|" + (int)t.PoolIndex + "|" + CoopBehaviour.F3(lp) + "|" + F(q.x) + "|" + F(q.y) + "|" + F(q.z) + "|" + F(q.w);
        }

        static string DropLine(Tracked t)
        {
            PickupItem pi = t.Go.GetComponent<PickupItem>();
            return "IT_D|" + t.Id + "|" + (int)pi.iItem.index + "|" + pi.amount + "|" + CoopBehaviour.F3(t.Go.transform.localPosition);
        }

        // Drops: PlayerInventory.DropItem takes a DropItem object from the pool and parents it to the raft.
        static void ScanDrops(Transform raft)
        {
            var pool = Refl.GetAny(PoolManager.singleton, "itemsInPool") as Dictionary<ItemIndex, List<GameObject>>;
            List<GameObject> list;
            if (pool == null || !pool.TryGetValue(ItemIndex.DropItem, out list)) return;
            foreach (GameObject go in list)
            {
                if (go == null || !go.activeInHierarchy || go.transform.parent != raft || _byGo.ContainsKey(go.GetInstanceID())) continue;
                PickupItem pi = go.GetComponent<PickupItem>();
                if (pi == null || pi.iItem == null) continue;
                Tracked t = new Tracked { Id = NewId(), Go = go, PoolIndex = ItemIndex.DropItem, Parent = raft, Drop = true, Mine = true, Born = Time.time };
                Add(t);
                CoopLog.Write("IT local drop id=" + t.Id + " item=" + pi.iItem.index + " x" + pi.amount);
                if (ShouldSend) C.Send(DropLine(t));
            }
        }

        static void ApplyCorrections()
        {
            float k = Mathf.Clamp01(Time.deltaTime * 4f);
            foreach (Tracked t in _byId.Values)
            {
                if (t.Mine || t.Corr == Vector3.zero) continue;
                Vector3 step = t.Corr * k;
                if (t.Corr.sqrMagnitude < 0.0001f) step = t.Corr;
                t.Go.transform.position += step;
                t.Corr -= step;
            }
        }

        static void SendCorrections(Transform raft)
        {
            if (!ShouldSend) return;
            bool all = Time.time >= _nextCorr, drops = Time.time >= _nextDropCorr;
            if (!all && !drops) return;
            if (all) _nextCorr = Time.time + 1f;
            _nextDropCorr = Time.time + 0.25f;
            System.Text.StringBuilder sb = null; int n = 0;
            foreach (Tracked t in _byId.Values)
            {
                if (!t.Mine || (!all && !(t.Drop && Time.time - t.Born < 4f))) continue;
                Vector3 lp = raft.InverseTransformPoint(t.Go.transform.position);
                if (sb == null) sb = new System.Text.StringBuilder("IT_P|"); else sb.Append(';');
                sb.Append(t.Id).Append(',').Append(F(lp.x)).Append(',').Append(F(lp.y)).Append(',').Append(F(lp.z));
                if (++n >= 40) { C.Send(sb.ToString()); sb = null; n = 0; }
            }
            if (sb != null) C.Send(sb.ToString());
        }

        static void SendSnapshot()
        {
            C.Send("IT_CLEAR");
            int n = 0;
            List<PlankSpawner> sp = Spawners();
            foreach (Tracked t in _byId.Values)
            {
                if (t.Drop) { if (t.Mine) { C.Send(DropLine(t)); n++; } continue; }
                int si = sp.FindIndex(s => s != null && s.transform == t.Parent);
                if (si >= 0) { C.Send(SpawnLine(t, si)); n++; }
            }
            CoopLog.Write("IT snapshot sent items=" + n);
        }

        // ---------------- remote ----------------

        static void ClearRemote()
        {
            List<Tracked> rm = new List<Tracked>();
            foreach (Tracked t in _byId.Values) if (!t.Mine) rm.Add(t);
            foreach (Tracked t in rm) ReturnToPool(t);
        }

        static void OnSpawn(string[] f)
        {
            if (!C.LocalReady || !C.IsClient) return;
            int id = Fmt.Pi(f[1]);
            if (_byId.ContainsKey(id)) return;
            List<PlankSpawner> sp = Spawners();
            int si = Fmt.Pi(f[2]);
            if (si < 0 || si >= sp.Count) { CoopLog.Write("IT spawn: no spawner " + si); return; }
            ItemIndex idx = (ItemIndex)Fmt.Pi(f[3]);
            GameObject go = PoolManager.singleton.GetObjectFromPool(idx);
            if (go == null) { CoopLog.Write("IT spawn: pool empty for " + idx); return; }
            Transform raft = C.Raft();
            Quaternion q = new Quaternion(Fmt.P(f[7]), Fmt.P(f[8]), Fmt.P(f[9]), Fmt.P(f[10]));
            go.transform.position = raft.TransformPoint(CoopBehaviour.P3(f, 4));
            go.transform.rotation = raft.rotation * q;
            go.transform.SetParent(sp[si].transform);
            Add(new Tracked { Id = id, Go = go, PoolIndex = idx, Parent = sp[si].transform, Born = Time.time });
        }

        static void OnDrop(string[] f)
        {
            if (!C.LocalReady) return;
            int id = Fmt.Pi(f[1]);
            if (_byId.ContainsKey(id)) return;
            GameObject go = PoolManager.singleton.GetObjectFromPool(ItemIndex.DropItem);
            if (go == null) return;
            PickupItem pi = go.GetComponent<PickupItem>();
            Transform raft = C.Raft();
            go.transform.SetParent(raft);
            go.transform.localPosition = CoopBehaviour.P3(f, 4);
            pi.iItem = Inventory.GetItemOfType((ItemIndex)Fmt.Pi(f[2]));
            pi.amount = Fmt.Pi(f[3]);
            pi.isDropped = true;
            Tracked t = new Tracked { Id = id, Go = go, PoolIndex = ItemIndex.DropItem, Parent = raft, Drop = true, Born = Time.time };
            Rigidbody rb = go.GetComponent<Rigidbody>();
            if (rb != null) { rb.velocity = Vector3.zero; rb.isKinematic = true; t.Kinematic = true; }
            DropItem di = go.GetComponent<DropItem>();
            if (di != null) di.ResetItem();
            Add(t);
            CoopLog.Write("IT remote drop applied id=" + id + " item=" + pi.iItem.index + " x" + pi.amount);
        }

        static void OnPos(string[] f)
        {
            if (!C.LocalReady || f.Length < 2) return;
            Transform raft = C.Raft();
            foreach (string e in f[1].Split(';'))
            {
                string[] p = e.Split(',');
                if (p.Length < 4) continue;
                Tracked t;
                if (!_byId.TryGetValue(Fmt.Pi(p[0]), out t) || t.Mine) continue;
                Vector3 target = raft.TransformPoint(new Vector3(Fmt.P(p[1]), Fmt.P(p[2]), Fmt.P(p[3])));
                Vector3 d = target - t.Go.transform.position;
                if (d.sqrMagnitude > 4f) { t.Go.transform.position = target; t.Corr = Vector3.zero; }
                else t.Corr = d;
            }
        }

        static void OnRemove(string[] f)
        {
            if (!C.LocalReady) return;
            int id = Fmt.Pi(f[1]);
            Tracked t;
            if (!_byId.TryGetValue(id, out t)) return; // already gone here (despawned or picked)
            if (t.Go != null && t.Go.transform.parent != null && t.Go.transform.parent.GetComponent<ItemCollector>() != null)
            {
                CoopLog.Write("IT race: id=" + id + " already in my collector; both players keep it");
                Forget(t);
                return;
            }
            ReturnToPool(t);
            if (f.Length > 2 && f[2] == "take") CoopLog.Write("IT remote take applied id=" + id);
        }

        // ---------------- test ----------------

        static string[] _tA, _t1, _t2, _t3;
        static int _ts;
        static float _tt;
        static int _hostPick = -1, _hostDrop = -1, _clientPick = -1;
        static bool _ok1, _okHostPick;
        static string _why1 = "";
        static int _invBefore;

        static int InvTotal()
        {
            int n = 0;
            foreach (Slot s in PlayerInventory.Singleton.allSlots) if (s != null && s.iItem != null) n += s.amount;
            return n;
        }

        static Pickup FindPickup()
        {
            Pickup p = UnityEngine.Object.FindObjectOfType<Pickup>();
            if (p != null) return p;
            foreach (Pickup q in Resources.FindObjectsOfTypeAll<Pickup>()) if (q.gameObject.scene.IsValid()) return q;
            return null;
        }

        // The youngest floating item in the water (farthest from the despawn zone).
        static Tracked Youngest()
        {
            Tracked best = null;
            foreach (Tracked t in _byId.Values)
                if (!t.Drop && t.Go.activeInHierarchy && (best == null || t.Born > best.Born)) best = t;
            return best;
        }

        // Picks an item up through the game's own Pickup.PickupItem, so the hook path runs.
        static bool GamePickup(Tracked t, out int gained)
        {
            int before = InvTotal();
            Refl.Call(FindPickup(), "PickupItem", t.Go.GetComponent<PickupItem>());
            gained = InvTotal() - before;
            return !t.Go.activeInHierarchy && gained > 0;
        }

        static void OnTestQuery(string[] f)
        {
            // client: compare host's list with what I have
            int n = Fmt.Pi(f[1]), matched = 0, mine = 0; float maxErr = 0f;
            Transform raft = C.Raft();
            if (f.Length > 2 && f[2].Length > 0)
                foreach (string e in f[2].Split(';'))
                {
                    string[] p = e.Split(',');
                    Tracked t;
                    if (!_byId.TryGetValue(Fmt.Pi(p[0]), out t) || !t.Go.activeInHierarchy) continue;
                    float err = Vector3.Distance(raft.InverseTransformPoint(t.Go.transform.position), new Vector3(Fmt.P(p[1]), Fmt.P(p[2]), Fmt.P(p[3])));
                    maxErr = Mathf.Max(maxErr, err);
                    if (err < 1.5f) matched++;
                }
            foreach (Tracked t in _byId.Values) if (!t.Drop && !t.Mine) mine++;
            CoopLog.Write("IT test query host=" + n + " matched=" + matched + " clientFloating=" + mine + " maxErr=" + F(maxErr));
            C.Send("IT_TA|" + n + "|" + matched + "|" + mine + "|" + F(maxErr));
        }

        static bool Test(float e)
        {
            return C.IsHost ? HostTest(e) : ClientTest(e);
        }

        static bool Finish(bool ok, string msg)
        {
            CoopLog.Write("TEST Items " + (ok ? "PASS " : "FAIL ") + msg);
            return true;
        }

        static bool HostTest(float e)
        {
            if (e > 150f) { if (C.Connected) C.Send("IT_T3|0|host timed out at step " + _ts); return Finish(false, "host timeout at step " + _ts); }
            Transform raft = C.Raft();
            switch (_ts)
            {
                case 0:
                    {
                        int n = 0; System.Text.StringBuilder sb = new System.Text.StringBuilder();
                        foreach (Tracked t in _byId.Values)
                        {
                            if (t.Drop || !t.Go.activeInHierarchy) continue;
                            Vector3 lp = raft.InverseTransformPoint(t.Go.transform.position);
                            if (n++ > 0) sb.Append(';');
                            sb.Append(t.Id).Append(',').Append(F(lp.x)).Append(',').Append(F(lp.y)).Append(',').Append(F(lp.z));
                        }
                        if (e < 4f || n < 3) return false;
                        C.Send("IT_TQ|" + n + "|" + sb);
                        CoopLog.Write("TEST Items host sent " + n + " floating items for comparison");
                        _ts = 1; return false;
                    }
                case 1:
                    {
                        if (_tA == null) return false;
                        int n = Fmt.Pi(_tA[1]), matched = Fmt.Pi(_tA[2]), cl = Fmt.Pi(_tA[3]);
                        _ok1 = n > 0 && matched >= n - 1 && Math.Abs(cl - n) <= 2;
                        _why1 = "spawnSync host=" + n + " clientMatched=" + matched + " clientFloating=" + cl + " maxErr=" + _tA[4];
                        CoopLog.Write("TEST Items host " + _why1 + (_ok1 ? " ok" : " BAD"));
                        Tracked y = Youngest();
                        if (y == null) return Finish(false, "no floating item to pick");
                        _hostPick = y.Id;
                        int gained;
                        _okHostPick = GamePickup(y, out gained);
                        CoopLog.Write("TEST Items host picked id=" + _hostPick + " via Pickup.PickupItem gained=" + gained);
                        PlayerInventory.Singleton.DropItem(Inventory.GetItemOfType(ItemIndex.Plank), 1);
                        _tt = e; _ts = 2; return false;
                    }
                case 2:
                    {
                        if (e - _tt < 1.5f) return false;
                        foreach (Tracked t in _byId.Values) if (t.Drop && t.Mine && t.Id > _hostDrop) _hostDrop = t.Id;
                        C.Send("IT_T1|" + _hostPick + "|" + _hostDrop);
                        _invBefore = InvTotal();
                        _ts = 3; return false;
                    }
                case 3:
                    {
                        if (_t2 == null) return false;
                        _clientPick = Fmt.Pi(_t2[1]);
                        _tt = e; _ts = 4; return false;
                    }
                default:
                    {
                        if (e - _tt < 1.5f) return false;
                        bool goneHere = !_byId.ContainsKey(_clientPick);
                        int invDelta = InvTotal() - _invBefore;
                        bool clientOk = _t2[2] == "1";
                        bool ok = _ok1 && _okHostPick && goneHere && invDelta == 0 && clientOk;
                        string msg = _why1 + " hostPick=" + _hostPick + (_okHostPick ? " ok" : " BAD") + " clientPick=" + _clientPick
                            + " goneOnHost=" + goneHere + " hostInvDelta=" + invDelta + " client[" + _t2[3] + "]";
                        C.Send("IT_T3|" + (ok ? 1 : 0) + "|" + msg.Replace('|', '/'));
                        return Finish(ok, msg);
                    }
            }
        }

        static bool ClientTest(float e)
        {
            if (e > 160f) return Finish(false, "client timeout at step " + _ts);
            switch (_ts)
            {
                case 0:
                    {
                        if (_t1 == null) return false;
                        int hp = Fmt.Pi(_t1[1]), hd = Fmt.Pi(_t1[2]);
                        bool pickGone = !_byId.ContainsKey(hp);
                        Tracked d; bool dropSeen = hd >= 0 && _byId.TryGetValue(hd, out d) && d.Go.activeInHierarchy;
                        Tracked y = Youngest();
                        int gained = 0; bool picked = false;
                        if (y != null) { _clientPick = y.Id; picked = GamePickup(y, out gained); }
                        bool ok = pickGone && dropSeen && picked;
                        string detail = "hostPickGoneOnClient=" + pickGone + " hostDropSeen=" + dropSeen + " clientPicked=" + _clientPick + " gained=" + gained;
                        CoopLog.Write("TEST Items client " + detail);
                        C.Send("IT_T2|" + _clientPick + "|" + (ok ? 1 : 0) + "|" + detail);
                        _ts = 1; return false;
                    }
                default:
                    {
                        if (_t3 == null) return false;
                        return Finish(_t3[1] == "1", "(host verdict) " + (_t3.Length > 2 ? _t3[2] : ""));
                    }
            }
        }
    }
}
