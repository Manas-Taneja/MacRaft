// Stations module: shared chests, crop plots and cooking stands.
// Stations are addressed by CoopBehaviour.BlockKey (type + raft-local position).
// Local changes are detected by polling each station's state (chest slots, plot slots,
// stand item) every 0.1 s and sent as events; the receiver applies them and records the
// new state as its baseline so nothing is echoed back.
// Timing is host-authoritative: the host sends plant grow timers and cooking timers every
// second, and the client's Plant.Update / CookingStand.Update prefixes hold its timers just
// short of completion until the host says the plant is grown / the food is cooked.
// Messages (key = type|x|y|z):
//   ST_INV|key|idx:amt,idx:amt,...   full chest contents (host echoes client's to converge)
//   ST_PL|key|slot|plantIndex|timer  a plant appeared in a plot slot
//   ST_PH|key|slot                   a plant was harvested / removed
//   ST_CK|key|item|timer             cooking started
//   ST_CR|key                        cooked item taken out (stand idle)
//   ST_GT|key|slot|timer             host -> client grow timer
//   ST_CT|key|item|timer|complete    host -> client cooking timer / completion
using System;
using System.Collections.Generic;
using System.Text;
using UnityEngine;
using CoopMod;

namespace CoopMod.Modules
{
    public static class StationsHooks
    {
        // Client: hold the cooking timer short of completion until the host completes it.
        public static void PreStandUpdate(CookingStand self)
        {
            try
            {
                CoopBehaviour c = CoopBehaviour.Instance;
                if (c == null || !c.IsClient || !c.Connected || self == null) return;
                if (!self.IsBusy || self.IsComplete || Stations.HostDone.Contains(self.GetInstanceID())) return;
                ICookable cur = Refl.Get<ICookable>(self, "currentItem");
                if (cur == null) return;
                float cap = cur.cooktime - 0.5f;
                if (self.GetCookingTimer() > cap) self.SetCookingTimer(Mathf.Max(0f, cap));
            }
            catch (Exception e) { Stations.LogOnce("PreStandUpdate failed: " + e); }
        }

        // Client: hold the grow timer short of completion until the host says it is grown.
        public static void PrePlantUpdate(Plant self)
        {
            try
            {
                CoopBehaviour c = CoopBehaviour.Instance;
                if (c == null || !c.IsClient || !c.Connected || self == null) return;
                if (self.FullyGrown() || Stations.HostDone.Contains(self.GetInstanceID())) return;
                float cap = self.growTime - 0.5f;
                if (self.GetGrowTimer() > cap) self.SetGrowTimer(Mathf.Max(0f, cap));
            }
            catch (Exception e) { Stations.LogOnce("PrePlantUpdate failed: " + e); }
        }
    }

    public static class Stations
    {
        // instance ids (CookingStand / Plant) the host has declared complete
        public static readonly HashSet<int> HostDone = new HashSet<int>();
        static readonly Dictionary<int, string> _chest = new Dictionary<int, string>();
        static readonly Dictionary<int, string[]> _plot = new Dictionary<int, string[]>();
        static readonly Dictionary<int, string> _stand = new Dictionary<int, string>();
        static readonly Dictionary<int, bool> _standComplete = new Dictionary<int, bool>();
        static float _nextPoll, _nextTimers;
        static readonly HashSet<string> _logged = new HashSet<string>();

        static CoopBehaviour C { get { return CoopBehaviour.Instance; } }

        public static void LogOnce(string s) { if (_logged.Add(s)) CoopLog.Write(s); }

        public static void Register()
        {
            CoopBehaviour.Handlers["ST_INV"] = OnInv;
            CoopBehaviour.Handlers["ST_PL"] = OnPlant;
            CoopBehaviour.Handlers["ST_PH"] = OnHarvest;
            CoopBehaviour.Handlers["ST_CK"] = OnCook;
            CoopBehaviour.Handlers["ST_CR"] = OnRetrieve;
            CoopBehaviour.Handlers["ST_GT"] = OnGrowTimer;
            CoopBehaviour.Handlers["ST_CT"] = OnCookTimer;
            CoopBehaviour.Updaters.Add(Poll);
            CoopBehaviour.SnapshotWriters.Add(WriteSnapshot);
            CoopBehaviour.SceneResetters.Add(Reset);
            CoopBehaviour.Tests.Add(StationsTest.Step);
        }

        static void Reset()
        {
            HostDone.Clear(); _chest.Clear(); _plot.Clear(); _stand.Clear(); _standComplete.Clear();
            StationsTest.Reset();
        }

        // ---------------- state capture ----------------

        public static Inventory ChestInv(Block b)
        {
            Chest ch = b.GetComponent<Chest>();
            return ch == null ? null : ch.GetInventoryReference();
        }

        // Uses the save format's RGD_Inventory/RGD_Slot to read the slots.
        public static string ChestSig(Inventory inv)
        {
            RGD_Inventory rgd = new RGD_Inventory(inv);
            StringBuilder sb = new StringBuilder();
            bool any = false;
            for (int i = 0; i < rgd.slots.Count; i++)
            {
                if (i > 0) sb.Append(',');
                RGD_Slot s = rgd.slots[i];
                if (s.index != ItemIndex.None) any = true;
                sb.Append((int)s.index).Append(':').Append(s.amount);
            }
            return any ? sb.ToString() : "";
        }

        static string SlotState(PlantationSlot s)
        {
            return s.busy && s.plant != null ? ((int)s.plant.plantIndex).ToString() : "";
        }

        static string StandState(CookingStand s)
        {
            return s.IsBusy ? ((int)s.GetCurrentItem()).ToString() : "";
        }

        static string Key(Block b) { return CoopBehaviour.BlockKey(b); }

        // ---------------- polling ----------------

        static void Poll()
        {
            CoopBehaviour c = C;
            if (c == null || !c.WorldSynced) return;
            if (Time.time < _nextPoll) return;
            _nextPoll = Time.time + 0.1f;
            bool sendTimers = c.IsHost && Time.time >= _nextTimers;
            if (sendTimers) _nextTimers = Time.time + 1f;
            BlockPlacer placer = c.Placer();
            if (placer == null) return;
            foreach (Block b in placer.allPlacedBlocks)
            {
                if (b == null) continue;
                int id = b.GetInstanceID();
                Inventory inv = ChestInv(b);
                if (inv != null)
                {
                    string s = ChestSig(inv), old;
                    if (!_chest.TryGetValue(id, out old)) old = "";
                    if (s != old) { _chest[id] = s; c.Send("ST_INV|" + Key(b) + "|" + s); CoopLog.Write("stations: chest change sent " + b.type + " [" + s + "]"); }
                }
                Cropplot plot = b.GetComponent<Cropplot>();
                if (plot != null) PollPlot(c, b, plot, sendTimers);
                CookingStand st = b.GetComponent<CookingStand>();
                if (st != null) PollStand(c, b, st, sendTimers);
            }
        }

        static string[] PlotArr(Block b, Cropplot plot)
        {
            string[] arr;
            int id = b.GetInstanceID();
            int n = plot.GetSlots().Count;
            if (!_plot.TryGetValue(id, out arr) || arr.Length != n) { arr = new string[n]; for (int i = 0; i < n; i++) arr[i] = ""; _plot[id] = arr; }
            return arr;
        }

        static void PollPlot(CoopBehaviour c, Block b, Cropplot plot, bool sendTimers)
        {
            List<PlantationSlot> slots = plot.GetSlots();
            string[] arr = PlotArr(b, plot);
            for (int i = 0; i < slots.Count; i++)
            {
                string s = SlotState(slots[i]);
                if (s != arr[i])
                {
                    arr[i] = s;
                    if (s == "") { c.Send("ST_PH|" + Key(b) + "|" + i); CoopLog.Write("stations: harvest sent slot " + i); }
                    else { c.Send("ST_PL|" + Key(b) + "|" + i + "|" + s + "|" + Fmt.F(slots[i].plant.GetGrowTimer())); CoopLog.Write("stations: plant sent slot " + i + " plant=" + slots[i].plant.plantIndex); }
                }
                else if (sendTimers && s != "")
                    c.Send("ST_GT|" + Key(b) + "|" + i + "|" + Fmt.F(slots[i].plant.GetGrowTimer()));
            }
        }

        static void PollStand(CoopBehaviour c, Block b, CookingStand st, bool sendTimers)
        {
            int id = b.GetInstanceID();
            string s = StandState(st), old;
            if (!_stand.TryGetValue(id, out old)) old = "";
            if (s != old)
            {
                _stand[id] = s;
                if (s == "") { c.Send("ST_CR|" + Key(b)); CoopLog.Write("stations: cooking retrieve sent"); }
                else { c.Send("ST_CK|" + Key(b) + "|" + s + "|" + Fmt.F(st.GetCookingTimer())); CoopLog.Write("stations: cooking start sent item=" + st.GetCurrentItem()); }
            }
            if (!c.IsHost) return;
            bool comp = st.IsComplete, was;
            _standComplete.TryGetValue(id, out was);
            if (comp != was || (sendTimers && st.IsBusy))
            {
                _standComplete[id] = comp;
                if (st.IsBusy) c.Send("ST_CT|" + Key(b) + "|" + (int)st.GetCurrentItem() + "|" + Fmt.F(Mathf.Min(st.GetCookingTimer(), 1e6f)) + "|" + (comp ? 1 : 0));
                if (comp && !was) CoopLog.Write("stations: host cooking complete sent");
            }
        }

        // Host: full station state after the raft snapshot (blocks already exist on the client).
        static void WriteSnapshot()
        {
            CoopBehaviour c = C;
            BlockPlacer placer = c.Placer();
            int n = 0;
            _chest.Clear(); _plot.Clear(); _stand.Clear(); _standComplete.Clear();
            foreach (Block b in placer.allPlacedBlocks)
            {
                if (b == null) continue;
                Inventory inv = ChestInv(b);
                if (inv != null) { string s = ChestSig(inv); _chest[b.GetInstanceID()] = s; if (s != "") { c.Send("ST_INV|" + Key(b) + "|" + s); n++; } }
                Cropplot plot = b.GetComponent<Cropplot>();
                if (plot != null)
                {
                    // RGD_Cropplot captures plant index + grow timer per slot, like a save.
                    RGD_Cropplot rgd = new RGD_Cropplot(plot);
                    string[] arr = PlotArr(b, plot);
                    for (int i = 0; i < rgd.plantationSlots.Count && i < arr.Length; i++)
                    {
                        RGD_PlantationSlot ps = rgd.plantationSlots[i];
                        arr[i] = SlotState(plot.GetSlots()[i]);
                        if (arr[i] == "") continue;
                        c.Send("ST_PL|" + Key(b) + "|" + i + "|" + (int)ps.plantIndex + "|" + Fmt.F(ps.growTimer)); n++;
                    }
                }
                CookingStand st = b.GetComponent<CookingStand>();
                if (st != null)
                {
                    RGD_CookingStand rgd = new RGD_CookingStand(st);
                    _stand[b.GetInstanceID()] = StandState(st);
                    _standComplete[b.GetInstanceID()] = rgd.isComplete;
                    if (rgd.busy)
                    {
                        c.Send("ST_CK|" + Key(b) + "|" + (int)rgd.currentItemIndex + "|" + Fmt.F(Mathf.Min(rgd.cookingTimer, 1e6f)));
                        c.Send("ST_CT|" + Key(b) + "|" + (int)rgd.currentItemIndex + "|" + Fmt.F(Mathf.Min(rgd.cookingTimer, 1e6f)) + "|" + (rgd.isComplete ? 1 : 0));
                        n++;
                    }
                }
            }
            CoopLog.Write("stations: snapshot sent entries=" + n);
        }

        // ---------------- apply ----------------

        static Block Find(string[] f, string what)
        {
            Block b = C.FindBlock(f, 1);
            if (b == null) CoopLog.Write("stations: " + what + " no block at " + string.Join("|", f, 1, 4));
            return b;
        }

        static void OnInv(string[] f)
        {
            if (!C.LocalReady) return;
            Block b = Find(f, "ST_INV"); if (b == null) return;
            Inventory inv = ChestInv(b); if (inv == null) return;
            string sig = f.Length > 5 ? f[5] : "";
            string[] parts = sig == "" ? new string[0] : sig.Split(',');
            for (int i = 0; i < inv.GetSlotCount(); i++)
            {
                Slot slot = inv.GetSlot(i);
                ItemIndex idx = ItemIndex.None; int amt = 0;
                if (i < parts.Length)
                {
                    string[] p = parts[i].Split(':');
                    idx = (ItemIndex)Fmt.Pi(p[0]); amt = Fmt.Pi(p[1]);
                }
                IItem item = Inventory.GetItemOfType(idx);
                slot.SetItem(item, item == null ? 0 : amt);
            }
            string now = ChestSig(inv);
            _chest[b.GetInstanceID()] = now;
            CoopLog.Write("stations: remote chest applied " + b.type + " [" + now + "]");
            // Host echoes the client's state so concurrent edits converge on one version.
            if (C.IsHost) C.Send("ST_INV|" + Key(b) + "|" + now);
        }

        public static Plant PlantPrefab(ItemIndex index)
        {
            Plant p = PlantComponent.GetPlantByIndex(index);
            if (p != null) return p;
            foreach (PlantComponent pc in Resources.FindObjectsOfTypeAll<PlantComponent>())
                if (pc.plantPrefab != null && pc.plantPrefab.plantIndex == index) return pc.plantPrefab;
            foreach (Plant pl in Resources.FindObjectsOfTypeAll<Plant>())
                if (pl.plantIndex == index && !pl.gameObject.scene.IsValid()) return pl;
            return null;
        }

        // Plants into a specific slot: Cropplot.Plant takes the first free slot, so the other
        // free slots are marked busy for the call.
        public static Plant PlantInSlot(Cropplot plot, int slot, Plant prefab)
        {
            List<PlantationSlot> slots = plot.GetSlots();
            List<PlantationSlot> blocked = new List<PlantationSlot>();
            for (int i = 0; i < slots.Count; i++) if (i != slot && !slots[i].busy) { slots[i].busy = true; blocked.Add(slots[i]); }
            try { return plot.Plant(prefab); }
            finally { foreach (PlantationSlot s in blocked) s.busy = false; }
        }

        static void OnPlant(string[] f)
        {
            if (!C.LocalReady) return;
            Block b = Find(f, "ST_PL"); if (b == null) return;
            Cropplot plot = b.GetComponent<Cropplot>(); if (plot == null) return;
            int slot = Fmt.Pi(f[5]); ItemIndex idx = (ItemIndex)Fmt.Pi(f[6]); float timer = Fmt.P(f[7]);
            List<PlantationSlot> slots = plot.GetSlots();
            if (slot < 0 || slot >= slots.Count) return;
            PlantationSlot ps = slots[slot];
            if (ps.busy && ps.plant != null)
            {
                if (ps.plant.plantIndex == idx) { ps.plant.SetGrowTimer(timer); }
                else { ps.plant.Pickup(); ps.busy = false; }
            }
            if (!(ps.busy && ps.plant != null))
            {
                Plant prefab = PlantPrefab(idx);
                if (prefab == null) { CoopLog.Write("stations: no plant prefab for " + idx); return; }
                Plant p = PlantInSlot(plot, slot, prefab);
                if (p == null) { CoopLog.Write("stations: plant failed slot " + slot); return; }
                p.SetGrowTimer(timer);
                if (C.IsClient && timer >= p.growTime) HostDone.Add(p.GetInstanceID());
            }
            PlotArr(b, plot)[slot] = SlotState(ps);
            CoopLog.Write("stations: remote plant applied slot " + slot + " plant=" + idx + " timer=" + Fmt.F(timer));
        }

        static void OnHarvest(string[] f)
        {
            if (!C.LocalReady) return;
            Block b = Find(f, "ST_PH"); if (b == null) return;
            Cropplot plot = b.GetComponent<Cropplot>(); if (plot == null) return;
            int slot = Fmt.Pi(f[5]);
            List<PlantationSlot> slots = plot.GetSlots();
            if (slot < 0 || slot >= slots.Count) return;
            PlantationSlot ps = slots[slot];
            if (ps.plant != null) ps.plant.Pickup();
            ps.busy = false;
            PlotArr(b, plot)[slot] = "";
            CoopLog.Write("stations: remote harvest applied slot " + slot);
        }

        static void ForceClear(CookingStand st)
        {
            if (st.IsComplete) { st.RetrieveItem(); return; }
            Refl.Set(st, "busy", false);
            Refl.Set(st, "currentItem", null);
            Refl.Set(st, "completeCookable", null);
            st.SetCookingTimer(0f);
            Refl.Call(st, "DisableItems");
            if (st.source != null) st.source.Stop();
            if (st.particleController != null) st.particleController.SetActive(false);
        }

        static void OnCook(string[] f)
        {
            if (!C.LocalReady) return;
            Block b = Find(f, "ST_CK"); if (b == null) return;
            CookingStand st = b.GetComponent<CookingStand>(); if (st == null) return;
            ItemIndex idx = (ItemIndex)Fmt.Pi(f[5]); float timer = Fmt.P(f[6]);
            if (st.IsBusy && st.GetCurrentItem() != idx) ForceClear(st);
            if (!st.IsBusy)
            {
                HostDone.Remove(st.GetInstanceID());
                st.StartCooking(Inventory.GetItemOfType(idx) as ICookable);
            }
            if (!st.IsComplete) st.SetCookingTimer(timer);
            _stand[b.GetInstanceID()] = StandState(st);
            CoopLog.Write("stations: remote cooking applied item=" + idx + " busy=" + st.IsBusy);
        }

        static void OnRetrieve(string[] f)
        {
            if (!C.LocalReady) return;
            Block b = Find(f, "ST_CR"); if (b == null) return;
            CookingStand st = b.GetComponent<CookingStand>(); if (st == null) return;
            if (st.IsBusy) ForceClear(st);
            HostDone.Remove(st.GetInstanceID());
            _stand[b.GetInstanceID()] = "";
            _standComplete[b.GetInstanceID()] = false;
            CoopLog.Write("stations: remote retrieve applied");
        }

        static void OnGrowTimer(string[] f)
        {
            if (!C.LocalReady || !C.IsClient) return;
            Block b = C.FindBlock(f, 1); if (b == null) return;
            Cropplot plot = b.GetComponent<Cropplot>(); if (plot == null) return;
            int slot = Fmt.Pi(f[5]); float timer = Fmt.P(f[6]);
            List<PlantationSlot> slots = plot.GetSlots();
            if (slot < 0 || slot >= slots.Count) return;
            Plant p = slots[slot].plant;
            if (p == null || !slots[slot].busy) return;
            if (timer >= p.growTime && HostDone.Add(p.GetInstanceID())) CoopLog.Write("stations: host says plant grown slot " + slot);
            if (!p.FullyGrown()) p.SetGrowTimer(timer);
        }

        static void OnCookTimer(string[] f)
        {
            if (!C.LocalReady || !C.IsClient) return;
            Block b = C.FindBlock(f, 1); if (b == null) return;
            CookingStand st = b.GetComponent<CookingStand>(); if (st == null) return;
            ItemIndex idx = (ItemIndex)Fmt.Pi(f[5]); float timer = Fmt.P(f[6]); bool comp = f[7] == "1";
            if (!st.IsBusy || st.GetCurrentItem() != idx) return;
            if (comp)
            {
                if (HostDone.Add(st.GetInstanceID())) CoopLog.Write("stations: host says cooking complete");
                if (!st.IsComplete) st.SetCookingTimer(float.MaxValue);
            }
            else if (!st.IsComplete) st.SetCookingTimer(timer);
        }
    }

    // In-game bot. Host builds a chest, crop plot and food cooking stand through
    // BlockPlacer.PlaceBlock (synced by the core), then both sides act and check each other.
    public static class StationsTest
    {
        static int _step;
        static float _stepAt;
        static bool _done;
        static readonly List<string> _ok = new List<string>();
        static float _lastLog;

        public static void Reset() { _step = 0; _stepAt = 0f; _done = false; _ok.Clear(); }

        static CoopBehaviour C { get { return CoopBehaviour.Instance; } }

        static T FindStation<T>(BlockType[] types) where T : Component
        {
            foreach (Block b in C.Placer().allPlacedBlocks)
            {
                if (b == null || Array.IndexOf(types, b.type) < 0) continue;
                T t = b.GetComponent<T>();
                if (t != null) return t;
            }
            return null;
        }
        static readonly BlockType[] ChestTypes = { BlockType.ChestSmall, BlockType.Chest, BlockType.ChestBig };
        static readonly BlockType[] PlotTypes = { BlockType.Cropplot };
        static readonly BlockType[] StandTypes = { BlockType.CookingStand_Food };

        static void Ok(string s) { if (!_ok.Contains(s)) { _ok.Add(s); CoopLog.Write("TEST Stations step ok: " + s); } }
        static void Next(float t) { _step++; _stepAt = t; }

        static bool Pass() { _done = true; CoopLog.Write("TEST Stations PASS " + (C.IsHost ? "host" : "client") + " " + string.Join(", ", _ok.ToArray())); return true; }
        static bool Fail(string why) { _done = true; CoopLog.Write("TEST Stations FAIL " + (C.IsHost ? "host" : "client") + " step=" + _step + " " + why + " ok=" + string.Join(", ", _ok.ToArray())); return true; }

        public static bool Step(float t)
        {
            if (_done) return true;
            if (t > 150f) return Fail("timeout");
            return C.IsHost ? Host(t) : Client(t);
        }

        static bool Host(float t)
        {
            Inventory chest = null; Cropplot plot = null; CookingStand stand = null;
            Chest ch = FindStation<Chest>(ChestTypes); if (ch != null) chest = ch.GetInventoryReference();
            plot = FindStation<Cropplot>(PlotTypes); stand = FindStation<CookingStand>(StandTypes);
            switch (_step)
            {
                case 0:
                    if (t < 1f) return false;
                    if (chest == null) TryPlace(BlockType.ChestSmall, BlockType.Chest, BlockType.ChestBig);
                    if (plot == null) TryPlace(BlockType.Cropplot);
                    if (stand == null) TryPlace(BlockType.CookingStand_Food);
                    Next(t); return false;
                case 1:
                    if (chest == null || plot == null || stand == null) { if (t - _stepAt > 5f) return Fail("stations not built chest=" + (chest != null) + " plot=" + (plot != null) + " stand=" + (stand != null)); return false; }
                    Ok("built 3 stations");
                    if (t - _stepAt < 4f) return false; // let the client spawn them
                    chest.AddItem(ItemIndex.Plank, 5);
                    CoopLog.Write("TEST Stations host put 5 planks in the chest");
                    {
                        ItemIndex seed = plot.acceptableItems.Count > 0 ? plot.acceptableItems[0] : ItemIndex.Potato_Raw;
                        Plant prefab = Stations.PlantPrefab(seed);
                        if (prefab == null) return Fail("no plant prefab for " + seed);
                        Plant p = plot.Plant(prefab); // same call as PlantComponent.Update
                        if (p == null) return Fail("plant failed");
                        CoopLog.Write("TEST Stations host planted " + seed + " growTime=" + p.growTime);
                    }
                    Next(t); return false;
                case 2:
                    {
                        bool chestOk = chest.GetItemCount(ItemIndex.Plank) == 3 && chest.GetItemCount(ItemIndex.Scrap) == 3;
                        if (chestOk) Ok("host sees client's chest edit");
                        if (stand.IsBusy && !stand.IsComplete) Ok("host sees client's cooking " + stand.GetCurrentItem());
                        if (chestOk && _ok.Exists(s => s.StartsWith("host sees client's cooking")))
                        {
                            ICookable cur = Refl.Get<ICookable>(stand, "currentItem");
                            stand.SetCookingTimer(cur.cooktime - 0.2f); // host owns timing: finish soon
                            Plant pl = plot.GetSlots()[0].plant;
                            if (pl != null) pl.SetGrowTimer(pl.growTime);
                            CoopLog.Write("TEST Stations host fast-forwarded cooking and growth");
                            Next(t);
                        }
                        else if (t - _stepAt > 60f) return Fail("client edits not seen chestOk=" + chestOk + " stand=" + stand.GetCurrentItem());
                        return false;
                    }
                case 3:
                    {
                        bool plantGone = !plot.GetSlots()[0].busy;
                        bool standIdle = !stand.IsBusy;
                        if (plantGone) Ok("host sees client's harvest");
                        if (standIdle) Ok("host sees client took the cooked food");
                        if (plantGone && standIdle) return Pass();
                        if (t - _stepAt > 40f) return Fail("plantGone=" + plantGone + " standIdle=" + standIdle);
                        return false;
                    }
            }
            return false;
        }

        static bool Client(float t)
        {
            Inventory chest = null; Cropplot plot = null; CookingStand stand = null;
            Chest ch = FindStation<Chest>(ChestTypes); if (ch != null) chest = ch.GetInventoryReference();
            plot = FindStation<Cropplot>(PlotTypes); stand = FindStation<CookingStand>(StandTypes);
            if (chest == null || plot == null || stand == null)
            {
                if (t - _lastLog > 10f) { _lastLog = t; CoopLog.Write("TEST Stations client waiting for stations chest=" + (chest != null) + " plot=" + (plot != null) + " stand=" + (stand != null)); }
                return false;
            }
            switch (_step)
            {
                case 0:
                    Ok("client sees 3 stations");
                    if (chest.GetItemCount(ItemIndex.Plank) == 5 && plot.GetSlots()[0].busy && plot.GetSlots()[0].plant != null)
                    {
                        Ok("client sees host's chest items");
                        Ok("client sees host's plant " + plot.GetSlots()[0].plant.plantIndex);
                        chest.RemoveItem(ItemIndex.Plank, 2);
                        chest.AddItem(ItemIndex.Scrap, 3);
                        CoopLog.Write("TEST Stations client took 2 planks, put 3 scrap");
                        ItemIndex food = stand.itemConnections[0].index;
                        stand.StartCooking(Inventory.GetItemOfType(food) as ICookable); // same call as CookComponent.Update
                        CoopLog.Write("TEST Stations client started cooking " + food + " busy=" + stand.IsBusy);
                        Next(t);
                    }
                    return false;
                case 1:
                    {
                        Plant pl = plot.GetSlots()[0].plant;
                        if (stand.IsComplete)
                        {
                            Ok("client sees host-completed cooking " + stand.GetCompleteItem());
                            IItem got = stand.RetrieveItem();
                            if (got != null) PlayerInventory.Singleton.AddItem(got, 1);
                            CoopLog.Write("TEST Stations client took cooked " + (got != null ? got.displayName : "null"));
                        }
                        if (pl != null && plot.GetSlots()[0].busy && pl.FullyGrown())
                        {
                            Ok("client sees host-grown plant");
                            // same steps as Plant.OnMouseOver harvest
                            Cost y = pl.GetYieldItem();
                            if (y != null) PlayerInventory.Singleton.AddItem(y.item, y.amount);
                            pl.Pickup();
                            CoopLog.Write("TEST Stations client harvested");
                        }
                        bool cooked = _ok.Exists(s => s.StartsWith("client sees host-completed"));
                        bool grown = _ok.Contains("client sees host-grown plant");
                        if (cooked && grown) { Next(t); }
                        else if (t - _stepAt > 60f) return Fail("cooked=" + cooked + " grown=" + grown);
                        return false;
                    }
                case 2:
                    if (t - _stepAt < 2f) return false;
                    if (chest.GetItemCount(ItemIndex.Plank) == 3 && chest.GetItemCount(ItemIndex.Scrap) == 3) Ok("client chest converged");
                    else return Fail("chest diverged");
                    return Pass();
            }
            return false;
        }

        // Places a block through BlockPlacer.PlaceBlock like the core's TestPlaceFoundation.
        static void TryPlace(params BlockType[] types)
        {
            BlockPlacer placer = C.Placer();
            foreach (BlockType type in types)
            {
                Block proto = placer.GetBlockFromType(type);
                if (proto == null) { CoopLog.Write("TEST Stations no prefab for " + type); continue; }
                foreach (Cost c in proto.buildCost) PlayerInventory.Singleton.AddItem(c.item.index, c.amount);
                Refl.Call(placer, "SelectBlock", proto);
                Block ghost = Refl.Get<Block>(placer, "selectedBlock");
                placer.SetGhostBlockState(true);
                List<BlockQuad> quads = new List<BlockQuad>(UnityEngine.Object.FindObjectsOfType<BlockQuad>());
                quads.Sort((a, b) => a.transform.position.x.CompareTo(b.transform.position.x) != 0 ? a.transform.position.x.CompareTo(b.transform.position.x) : a.transform.position.z.CompareTo(b.transform.position.z));
                int tried = 0;
                foreach (BlockQuad q in quads)
                {
                    if (!q.AcceptsBlock(ghost) || q.GetComponentInParent<Block>() == ghost) continue;
                    tried++;
                    Vector3 basePos = q.transform.position;
                    if (!ghost.snapsToQuads)
                    {
                        Collider qc = q.GetComponent<Collider>();
                        if (qc != null) { basePos = Helper.GetColliderCenter(qc); basePos.y = qc.bounds.max.y; }
                    }
                    ghost.transform.position = basePos + ghost.buildOffset;
                    ghost.transform.rotation = ghost.prefab.transform.rotation;
                    bool occupied = (bool)Refl.Call(placer, "PositionOccupied", ghost);
                    bool stable = ghost.IsStable();
                    if (occupied || !stable)
                    {
                        string hits = "";
                        if (occupied && ghost.occupyingComponent != null)
                            foreach (Collider col in ghost.occupyingComponent.colliders)
                                foreach (Collider h in Physics.OverlapBox(Helper.GetColliderCenter(col), Helper.GetColliderExtents(col) * 0.99f, col.transform.rotation, LayerMasks.MASK_block))
                                    hits += h.name + "/" + (h.GetComponentInParent<Block>() != null ? h.GetComponentInParent<Block>().type.ToString() : "-") + " ";
                        CoopLog.Write("TEST Stations quad " + q.name + " parent=" + (q.GetComponentInParent<Block>() != null ? q.GetComponentInParent<Block>().type.ToString() : "-") + " at " + ghost.transform.localPosition + " snapQ=" + ghost.snapsToQuads + " top=" + ghost.snapsToTopCollider + " occupied=" + occupied + " stable=" + stable + " hits=" + hits);
                        continue;
                    }
                    CoopLog.Write("TEST Stations placing " + type + " at " + ghost.transform.localPosition);
                    Refl.Call(placer, "PlaceBlock");
                    placer.SetGhostBlockState(false);
                    return;
                }
                CoopLog.Write("TEST Stations no free quad for " + type + " (accepting quads=" + tried + ")");
            }
            placer.SetGhostBlockState(false);
        }
    }
}
