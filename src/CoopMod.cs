// Raft prototype v1.04 (macOS) co-op mod.
// Injected into Assembly-CSharp.dll with Mono.Cecil (see coop/injector).
// Hooks:
//   GameManager.Awake            -> Bootstrap.Init()
//   StartMenuScreen.Start        -> Bootstrap.MenuInit()
//   BlockPlacer.PlaceBlock       -> Hooks.PrePlaceBlock(BlockPlacer)
//   BlockPlacer.RemoveBlock      -> Hooks.PreRemoveBlock(BlockPlacer, Block)
// Protocol: newline-delimited text over TCP, fields separated by '|'.
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Text;
using System.Threading;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace CoopMod
{
    public static class Bootstrap
    {
        public static void Init()
        {
            try { CoopLog.Configure(); CoopLog.Write("Bootstrap.Init (MainScene)"); CoopBehaviour.Ensure(); }
            catch (Exception e) { CoopLog.Write("Bootstrap.Init FAILED: " + e); }
        }

        public static void MenuInit()
        {
            try { CoopLog.Configure(); CoopLog.Write("Bootstrap.MenuInit"); CoopBehaviour.Ensure().OnMenu(); }
            catch (Exception e) { CoopLog.Write("Bootstrap.MenuInit FAILED: " + e); }
        }
    }

    public static class Hooks
    {
        public static void PrePlaceBlock(BlockPlacer self)
        {
            try
            {
                CoopBehaviour c = CoopBehaviour.Instance;
                if (c == null || c.ApplyingRemote) return;
                Block b = Refl.Get<Block>(self, "selectedBlock");
                if (b == null) return;
                c.OnLocalPlace(b);
            }
            catch (Exception e) { CoopLog.Write("PrePlaceBlock failed: " + e); }
        }

        public static void PreRemoveBlock(BlockPlacer self, Block block)
        {
            try
            {
                CoopBehaviour c = CoopBehaviour.Instance;
                if (c == null || c.ApplyingRemote || block == null) return;
                c.OnLocalRemove(block);
            }
            catch (Exception e) { CoopLog.Write("PreRemoveBlock failed: " + e); }
        }
    }

    public static class Refl
    {
        const BindingFlags F = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;
        public static T Get<T>(object o, string field) where T : class
        {
            FieldInfo fi = o.GetType().GetField(field, F);
            return fi == null ? null : fi.GetValue(o) as T;
        }
        public static void Set(object o, string field, object v)
        {
            FieldInfo fi = o.GetType().GetField(field, F);
            if (fi == null) throw new MissingFieldException(o.GetType().Name, field);
            fi.SetValue(o, v);
        }
        public static object GetAny(object o, string field)
        {
            FieldInfo fi = o.GetType().GetField(field, F);
            return fi == null ? null : fi.GetValue(o);
        }
        public static object Call(object o, string method, params object[] args)
        {
            MethodInfo mi = o.GetType().GetMethod(method, F);
            if (mi == null) throw new MissingMethodException(o.GetType().Name, method);
            return mi.Invoke(o, args);
        }
    }

    public static class CoopLog
    {
        private static readonly object _lock = new object();
        private static string _path;

        public static void Configure()
        {
            if (_path != null) return;
            try
            {
                string root = null;
                DirectoryInfo di = new DirectoryInfo(Application.dataPath);
                while (di != null)
                {
                    if (di.Name.EndsWith(".app", StringComparison.OrdinalIgnoreCase)) { root = di.Parent != null ? di.Parent.FullName : di.FullName; break; }
                    di = di.Parent;
                }
                _path = Path.Combine(root ?? Environment.CurrentDirectory, "coop.log");
            }
            catch { _path = Path.Combine(Environment.CurrentDirectory, "coop.log"); }
        }

        public static void Write(string msg)
        {
            try
            {
                if (_path == null) _path = Path.Combine(Environment.CurrentDirectory, "coop.log");
                lock (_lock) File.AppendAllText(_path, DateTime.Now.ToString("HH:mm:ss.fff") + " " + msg + Environment.NewLine);
            }
            catch { }
        }
    }

    public static class Fmt
    {
        static readonly CultureInfo I = CultureInfo.InvariantCulture;
        public static string F(float v) { return v.ToString("0.###", I); }
        public static float P(string s) { return float.Parse(s, I); }
        public static int Pi(string s) { return int.Parse(s, I); }
    }

    public class CoopBehaviour : MonoBehaviour
    {
        public const int Proto = 1;
        public static CoopBehaviour Instance;

        // config
        private string _role = "off";      // off | host | client
        private string _hostAddr = "127.0.0.1";
        private int _port = 7777;
        private bool _autostart;
        private bool _testBot;

        // net
        private TcpListener _listener;
        private TcpClient _client;
        private NetworkStream _stream;
        private volatile bool _running;
        private volatile bool _connected;
        private int _sessionId;
        private readonly object _inLock = new object();
        private readonly Queue<string> _inbox = new Queue<string>();
        private readonly object _outLock = new object();
        private readonly Queue<string> _outbox = new Queue<string>();
        private readonly AutoResetEvent _outSignal = new AutoResetEvent(false);
        private string _status = "Co-op off";

        // game state
        public bool ApplyingRemote;
        private bool _localReady;
        private bool _peerReady;
        private bool _gotHello;
        private bool _snapshotSent;
        private bool _snapshotReceived;
        private float _sceneTime;
        private bool _clientSceneRequested;
        private List<string> _snapBuffer;

        // remote avatar
        private bool _hasRemote;
        private Vector3 _remoteLocal;
        private float _remoteYaw;
        private GameObject _remote;
        private FriendAnimator _friendAnim;
        private Vector3 _lastRemoteLocal, _remoteVel;
        private float _animHold;
        private float _nextPosSend;
        private float _nextStateLog;
        private float _nextSharkCheck;
        private bool _loggedShark;

        // test bot
        private float _testTimer;
        private int _testStep;
        private Block _lastRemoteSpawned;
        private float _moduleTestStart;
        private float _shotStart;
        private int _shotPhase;
        private GameObject _shotCam;
        private string _shotDir;
        private bool _menuShotDone;
        private bool _hideGui;

        // ---------------- benchmark counters ----------------
        private bool _bench;
        private long _bytesOut, _bytesIn, _msgsOut, _msgsIn;
        private readonly System.Diagnostics.Stopwatch _clock = System.Diagnostics.Stopwatch.StartNew();
        private readonly List<float> _rtts = new List<float>();
        private float _nextPing, _benchWindowStart;
        private int _benchFrames;
        private long _wBytesOut, _wBytesIn, _wMsgsOut, _wMsgsIn;
        private readonly List<int> _testsDone = new List<int>();

        // menu GUI
        private string _ipField = "127.0.0.1";
        private string _portField = "7777";

        // ---------------- module API ----------------
        // A module is a static class in namespace CoopMod.Modules with `public static void Register()`.
        // Register() adds message handlers (keyed by the first '|' field), per-frame updaters
        // (run only while the local world is ready), snapshot writers (host, run after the raft
        // snapshot so blocks exist on the client) and test steps (RAFT_COOP_TEST=1 only).
        public static readonly Dictionary<string, Action<string[]>> Handlers = new Dictionary<string, Action<string[]>>();
        public static readonly List<Action> Updaters = new List<Action>();
        public static readonly List<Action> SnapshotWriters = new List<Action>();
        public static readonly List<Action> SceneResetters = new List<Action>();
        // Test step: called every frame after the core test finished, with seconds since then.
        // Return true when the module's test is done; log "TEST <name> PASS" or "TEST <name> FAIL <why>".
        public static readonly List<Func<float, bool>> Tests = new List<Func<float, bool>>();

        public bool IsHost { get { return _role == "host"; } }
        public bool IsClient { get { return _role == "client"; } }
        public bool Connected { get { return _connected; } }
        public bool LocalReady { get { return _localReady; } }
        public bool PeerReady { get { return _peerReady; } }
        public bool WorldSynced { get { return _connected && _peerReady && _localReady && (IsHost ? _snapshotSent : _snapshotReceived); } }
        public bool TestMode { get { return _testBot; } }

        private static void RegisterModules()
        {
            foreach (Type t in typeof(CoopBehaviour).Assembly.GetTypes())
            {
                if (t.Namespace != "CoopMod.Modules") continue;
                MethodInfo m = t.GetMethod("Register", BindingFlags.Public | BindingFlags.Static, null, Type.EmptyTypes, null);
                if (m == null) continue;
                try { m.Invoke(null, null); CoopLog.Write("module registered: " + t.Name); }
                catch (Exception e) { CoopLog.Write("module " + t.Name + " failed to register: " + e); }
            }
        }

        public static CoopBehaviour Ensure()
        {
            if (Instance != null) return Instance;
            GameObject go = new GameObject("CoopMod");
            DontDestroyOnLoad(go);
            Instance = go.AddComponent<CoopBehaviour>();
            RegisterModules();
            return Instance;
        }

        private void Awake()
        {
            Application.runInBackground = true;
            string role = Environment.GetEnvironmentVariable("RAFT_COOP_ROLE");
            string host = Environment.GetEnvironmentVariable("RAFT_COOP_HOST");
            string port = Environment.GetEnvironmentVariable("RAFT_COOP_PORT");
            int p;
            if (!string.IsNullOrEmpty(port) && int.TryParse(port, out p) && p > 0) { _port = p; _portField = port; }
            if (!string.IsNullOrEmpty(host)) { _hostAddr = host.Trim(); _ipField = _hostAddr; }
            _autostart = Environment.GetEnvironmentVariable("RAFT_COOP_AUTOSTART") == "1";
            _testBot = Environment.GetEnvironmentVariable("RAFT_COOP_TEST") == "1";
            _bench = Environment.GetEnvironmentVariable("RAFT_COOP_BENCH") == "1";
            string sd = Environment.GetEnvironmentVariable("RAFT_COOP_SHOTS");
            if (!string.IsNullOrEmpty(sd)) { _shotDir = sd; Directory.CreateDirectory(sd); }
            SceneManager.sceneLoaded += OnSceneLoaded;
            CoopLog.Write("CoopBehaviour.Awake proto=" + Proto + " envRole=" + (role ?? "") + " host=" + _hostAddr + " port=" + _port + " autostart=" + _autostart + " test=" + _testBot);
            if (!string.IsNullOrEmpty(role))
            {
                role = role.Trim().ToLowerInvariant();
                if (role == "host") StartHost();
                else if (role == "client" || role == "join") StartClient(_hostAddr, _port);
            }
        }

        public void OnMenu()
        {
            // Joiner sent to the menu by death while still connected: rejoin the host's world.
            if (_role == "client" && _connected && !_clientSceneRequested && GameManager.GameOver)
            {
                _clientSceneRequested = true;
                CoopLog.Write("client: back at menu while connected, rejoining host world");
                GameManager.CurrentGameFileName = "coop-joined.rgd";
                GameManager.IsInNewGame = true;
                SceneManager.LoadScene("MainScene");
                return;
            }
            if (_autostart && _role == "host" && !_clientSceneRequested)
            {
                _clientSceneRequested = true;
                CoopLog.Write("autostart: host loading new game");
                GameManager.CurrentGameFileName = "coop-test-host.rgd";
                GameManager.IsInNewGame = true;
                SceneManager.LoadScene("MainScene");
            }
        }

        private void OnSceneLoaded(Scene s, LoadSceneMode m)
        {
            _localReady = false;
            _sceneTime = 0f;
            _snapshotReceived = false;
            if (_remote != null) { Destroy(_remote); _remote = null; }
            CoopLog.Write("scene loaded: " + s.name);
            foreach (Action a in SceneResetters) { try { a(); } catch (Exception e) { CoopLog.Write("scene reset failed: " + e); } }
            if (s.name != "MainScene") { _clientSceneRequested = false; if (_connected) Send("UNREADY"); }
        }

        // ---------------- networking ----------------

        public void StartHost()
        {
            StopNet();
            _role = "host";
            _running = true;
            _status = "Hosting on port " + _port + ", waiting for friend";
            Thread t = new Thread(HostLoop) { IsBackground = true, Name = "CoopHost" };
            t.Start();
        }

        public void StartClient(string addr, int port)
        {
            StopNet();
            _role = "client";
            _hostAddr = addr;
            _port = port;
            _running = true;
            _status = "Connecting to " + addr + ":" + port;
            Thread t = new Thread(ClientLoop) { IsBackground = true, Name = "CoopClient" };
            t.Start();
        }

        private void HostLoop()
        {
            try
            {
                _listener = new TcpListener(IPAddress.Any, _port);
                _listener.Start();
                CoopLog.Write("host listening on 0.0.0.0:" + _port);
                while (_running)
                {
                    TcpClient c = _listener.AcceptTcpClient();
                    if (_connected) { CoopLog.Write("host: rejecting extra client (2 players max)"); c.Close(); continue; }
                    CoopLog.Write("host accepted " + c.Client.RemoteEndPoint);
                    RunSession(c);
                    if (_running) _status = "Friend left. Hosting on port " + _port;
                }
            }
            catch (Exception e) { if (_running) CoopLog.Write("host loop stopped: " + e.Message); }
        }

        private void ClientLoop()
        {
            int attempts = 0;
            while (_running)
            {
                attempts++;
                try
                {
                    TcpClient c = new TcpClient();
                    c.Connect(_hostAddr, _port);
                    CoopLog.Write("client connected after " + attempts + " attempt(s)");
                    attempts = 0;
                    RunSession(c);
                    if (_running) { _status = "Lost connection, retrying"; CoopLog.Write("client: session ended, reconnecting"); }
                }
                catch (Exception e)
                {
                    if (attempts == 1 || attempts % 20 == 0) CoopLog.Write("client connect attempt " + attempts + " failed: " + e.Message);
                }
                Thread.Sleep(1000);
            }
        }

        // Runs on the accept/connect thread until the connection drops.
        private void RunSession(TcpClient c)
        {
            _client = c;
            c.NoDelay = true;
            _stream = c.GetStream();
            lock (_outLock) _outbox.Clear();
            _connected = true;
            int sid = Interlocked.Increment(ref _sessionId);
            Enqueue("__CONNECTED");
            Send("HELLO|" + Proto + "|" + _role);
            Thread w = new Thread(() => WriterLoop(sid)) { IsBackground = true, Name = "CoopWriter" };
            w.Start();
            try
            {
                StreamReader sr = new StreamReader(_stream, Encoding.UTF8);
                while (_running)
                {
                    string line = sr.ReadLine();
                    if (line == null) { CoopLog.Write("remote closed connection"); break; }
                    Interlocked.Add(ref _bytesIn, line.Length + 1);
                    Interlocked.Increment(ref _msgsIn);
                    Enqueue(line);
                }
            }
            catch (Exception e) { CoopLog.Write("reader stopped: " + e.Message); }
            _connected = false;
            _outSignal.Set();
            try { c.Close(); } catch { }
            Enqueue("__DISCONNECTED");
        }

        private void WriterLoop(int sid)
        {
            try
            {
                while (_running && _connected && sid == _sessionId)
                {
                    _outSignal.WaitOne(100);
                    StringBuilder sb = null;
                    lock (_outLock)
                    {
                        if (_outbox.Count > 0)
                        {
                            sb = new StringBuilder();
                            while (_outbox.Count > 0) sb.Append(_outbox.Dequeue()).Append('\n');
                        }
                    }
                    if (sb == null) continue;
                    byte[] bytes = Encoding.UTF8.GetBytes(sb.ToString());
                    NetworkStream s = _stream;
                    if (s == null) break;
                    s.Write(bytes, 0, bytes.Length);
                    Interlocked.Add(ref _bytesOut, bytes.Length);
                }
            }
            catch (Exception e) { CoopLog.Write("writer stopped: " + e.Message); try { _client.Close(); } catch { } }
        }

        private void Enqueue(string line) { lock (_inLock) _inbox.Enqueue(line); }

        public void Send(string line)
        {
            if (!_connected) return;
            lock (_outLock) _outbox.Enqueue(line);
            Interlocked.Increment(ref _msgsOut);
            _outSignal.Set();
        }

        public void StopNet()
        {
            _running = false;
            _connected = false;
            try { if (_listener != null) _listener.Stop(); } catch { }
            try { if (_client != null) _client.Close(); } catch { }
            _listener = null; _client = null; _stream = null;
            _role = "off";
            _status = "Co-op off";
            ResetPeer();
        }

        private void ResetPeer()
        {
            _peerReady = false; _gotHello = false; _snapshotSent = false; _hasRemote = false; _snapBuffer = null;
            if (_remote != null) { Destroy(_remote); _remote = null; }
        }

        // ---------------- main thread ----------------

        private void Update()
        {
            try
            {
                _sceneTime += Time.deltaTime;
                Drain();
                if (_connected && Time.time >= _nextPing) { _nextPing = Time.time + 1f; Send("PING|" + _clock.Elapsed.TotalMilliseconds.ToString("0.###", CultureInfo.InvariantCulture)); }
                if (_bench) BenchTick();
                if (_shotDir != null && !_menuShotDone && _role == "off" && SceneManager.GetActiveScene().name != "MainScene" && _sceneTime > 4f)
                {
                    _menuShotDone = true;
                    Application.CaptureScreenshot(Path.Combine(_shotDir, "menu.png"));
                    CoopLog.Write("SHOT menu");
                }
                CheckReady();
                if (_localReady)
                {
                    if (_role == "host" && _peerReady && !_snapshotSent) SendSnapshot();
                    SendPosition();
                    UpdateAvatar();
                    if (_role == "client") SuppressClientShark();
                    LogState();
                    foreach (Action a in Updaters) { try { a(); } catch (Exception e) { CoopLog.Write("module update failed: " + e); } }
                    if (_testBot) TestBot();
                }
            }
            catch (Exception e) { CoopLog.Write("Update failed: " + e); }
        }

        private void Drain()
        {
            int n = 0;
            while (n++ < 2000)
            {
                string line;
                lock (_inLock) { if (_inbox.Count == 0) return; line = _inbox.Dequeue(); }
                try { Handle(line); }
                catch (Exception e) { CoopLog.Write("handle failed for '" + line + "': " + e); }
            }
        }

        private void Handle(string line)
        {
            if (line == "__CONNECTED") { ResetPeer(); _status = _role == "host" ? "Friend connected" : "Connected to host"; CoopLog.Write("session established role=" + _role); if (_localReady) Send("READY"); return; }
            if (line == "__DISCONNECTED") { ResetPeer(); CoopLog.Write("session closed"); return; }
            string[] f = line.Split('|');
            switch (f[0])
            {
                case "HELLO":
                    if (f.Length < 3 || Fmt.Pi(f[1]) != Proto) { CoopLog.Write("protocol mismatch: " + line); _status = "Version mismatch with friend"; try { _client.Close(); } catch { } return; }
                    _gotHello = true;
                    CoopLog.Write("hello from " + f[2]);
                    if (_role == "client" && SceneManager.GetActiveScene().name != "MainScene" && !_clientSceneRequested)
                    {
                        _clientSceneRequested = true;
                        CoopLog.Write("client: loading MainScene to join host");
                        GameManager.CurrentGameFileName = "coop-joined.rgd";
                        GameManager.IsInNewGame = true;
                        SceneManager.LoadScene("MainScene");
                    }
                    break;
                case "PING": Send("PONG|" + f[1]); break;
                case "PONG":
                    {
                        float rtt = (float)(_clock.Elapsed.TotalMilliseconds - double.Parse(f[1], CultureInfo.InvariantCulture));
                        if (_rtts.Count < 10000) _rtts.Add(rtt);
                        break;
                    }
                case "READY": _peerReady = true; _snapshotSent = false; CoopLog.Write("peer ready"); break;
                case "UNREADY": _peerReady = false; _hasRemote = false; if (_remote != null) { Destroy(_remote); _remote = null; } CoopLog.Write("peer left the world"); break;
                case "P":
                    _remoteLocal = new Vector3(Fmt.P(f[1]), Fmt.P(f[2]), Fmt.P(f[3]));
                    _remoteYaw = Fmt.P(f[4]);
                    _hasRemote = true;
                    break;
                case "SNAP_BEGIN": _snapBuffer = new List<string>(); break;
                case "SB": if (_snapBuffer != null) _snapBuffer.Add(line); break;
                case "SNAP_END": ApplySnapshot(); break;
                case "B": if (_localReady) { Block b = SpawnFromFields(f, 1); if (b != null) { _lastRemoteSpawned = b; CoopLog.Write("remote place applied type=" + b.type + " at " + b.transform.localPosition); } } break;
                case "R": if (_localReady) ApplyRemove(f); break;
                default:
                    Action<string[]> h;
                    if (Handlers.TryGetValue(f[0], out h)) h(f);
                    else CoopLog.Write("unknown message: " + line);
                    break;
            }
        }

        public BlockPlacer Placer()
        {
            BlockPlacer p = FindObjectOfType<BlockPlacer>();
            if (p != null) return p;
            foreach (BlockPlacer bp in Resources.FindObjectsOfTypeAll<BlockPlacer>())
                if (bp.gameObject.scene.IsValid()) return bp;
            return null;
        }

        public Transform Raft() { return GameManager.singleton != null ? GameManager.singleton.globalRaftParent : null; }

        private void CheckReady()
        {
            if (_localReady) return;
            // GameManager.DelayedStart loads the save at 2.5 s; wait past it.
            if (SceneManager.GetActiveScene().name != "MainScene" || _sceneTime < 4f) return;
            if (GameManager.singleton == null || GameManager.singleton.player == null || Raft() == null || Placer() == null) return;
            _localReady = true;
            _testTimer = 0f;
            CoopLog.Write("local world ready, blocks=" + Placer().allPlacedBlocks.Count);
            Send("READY");
        }

        // ---------------- raft sync ----------------

        public static string F3(Vector3 p) { return Fmt.F(p.x) + "|" + Fmt.F(p.y) + "|" + Fmt.F(p.z); }
        public static Vector3 P3(string[] f, int i) { return new Vector3(Fmt.P(f[i]), Fmt.P(f[i + 1]), Fmt.P(f[i + 2])); }
        // Blocks have no network id; they are addressed by type + raft-local position.
        public static string BlockKey(Block b) { return (int)b.type + "|" + F3(b.transform.localPosition); }
        public Block FindBlock(string[] f, int i)
        {
            BlockPlacer placer = Placer();
            if (placer == null) return null;
            BlockType type = (BlockType)Fmt.Pi(f[i]);
            Vector3 p = P3(f, i + 1);
            Block best = null; float bestD = 0.05f * 0.05f;
            foreach (Block b in placer.allPlacedBlocks)
            {
                if (b == null || b.type != type) continue;
                float d = (b.transform.localPosition - p).sqrMagnitude;
                if (d <= bestD) { bestD = d; best = b; }
            }
            return best;
        }

        private static string Pose(Block b)
        {
            Transform t = b.transform;
            Vector3 p = t.localPosition; Quaternion q = t.localRotation;
            return (int)b.type + "|" + Fmt.F(p.x) + "|" + Fmt.F(p.y) + "|" + Fmt.F(p.z) + "|" + Fmt.F(q.x) + "|" + Fmt.F(q.y) + "|" + Fmt.F(q.z) + "|" + Fmt.F(q.w) + "|" + b.health;
        }

        public void OnLocalPlace(Block b)
        {
            if (!_connected || !_localReady) return;
            Send("B|" + Pose(b));
            CoopLog.Write("local place sent type=" + b.type + " at " + b.transform.localPosition);
        }

        public void OnLocalRemove(Block b)
        {
            if (!_connected || !_localReady) return;
            Vector3 p = b.transform.localPosition;
            Send("R|" + (int)b.type + "|" + Fmt.F(p.x) + "|" + Fmt.F(p.y) + "|" + Fmt.F(p.z));
            CoopLog.Write("local remove sent type=" + b.type + " at " + p);
        }

        private Block SpawnFromFields(string[] f, int i)
        {
            BlockPlacer placer = Placer();
            Transform raft = Raft();
            if (placer == null || raft == null) return null;
            BlockType type = (BlockType)Fmt.Pi(f[i]);
            Block proto = placer.GetBlockFromType(type);
            if (proto == null || proto.prefab == null) { CoopLog.Write("no prefab for block type " + type); return null; }
            Vector3 pos = new Vector3(Fmt.P(f[i + 1]), Fmt.P(f[i + 2]), Fmt.P(f[i + 3]));
            Quaternion rot = new Quaternion(Fmt.P(f[i + 4]), Fmt.P(f[i + 5]), Fmt.P(f[i + 6]), Fmt.P(f[i + 7]));
            // Same steps as SaveAndLoad.RestoreRGDGame, in raft-local space.
            Transform t = Instantiate(proto.prefab, Vector3.zero, proto.prefab.transform.rotation).transform;
            t.SetParent(raft);
            t.localPosition = pos;
            t.localRotation = rot;
            Block b = t.GetComponent<Block>();
            if (f.Length > i + 8) b.health = Fmt.Pi(f[i + 8]);
            b.RemoveOverlapps();
            placer.allPlacedBlocks.Add(b);
            SoundManager.singleton.PlayClipAtPoint("PlaceObject", t.position);
            return b;
        }

        private void ApplyRemove(string[] f)
        {
            BlockPlacer placer = Placer();
            if (placer == null) return;
            BlockType type = (BlockType)Fmt.Pi(f[1]);
            Vector3 p = new Vector3(Fmt.P(f[2]), Fmt.P(f[3]), Fmt.P(f[4]));
            Block best = null; float bestD = 0.05f * 0.05f;
            foreach (Block b in placer.allPlacedBlocks)
            {
                if (b == null || b.type != type) continue;
                float d = (b.transform.localPosition - p).sqrMagnitude;
                if (d <= bestD) { bestD = d; best = b; }
            }
            if (best == null) { CoopLog.Write("remote remove: no matching block type=" + type + " at " + p); return; }
            ApplyingRemote = true;
            try { placer.RemoveBlock(best); }
            finally { ApplyingRemote = false; }
            CoopLog.Write("remote remove applied type=" + type + " at " + p);
        }

        private void SendSnapshot()
        {
            BlockPlacer placer = Placer();
            _snapshotSent = true;
            Send("SNAP_BEGIN");
            int n = 0;
            foreach (Block b in placer.allPlacedBlocks) { if (b == null) continue; Send("SB|" + Pose(b)); n++; }
            Send("SNAP_END");
            CoopLog.Write("snapshot sent blocks=" + n + " bytes~=" + (n * 60));
            foreach (Action a in SnapshotWriters) { try { a(); } catch (Exception e) { CoopLog.Write("snapshot writer failed: " + e); } }
        }

        private void ApplySnapshot()
        {
            List<string> lines = _snapBuffer;
            _snapBuffer = null;
            if (lines == null || !_localReady) { CoopLog.Write("snapshot ignored (not ready)"); return; }
            BlockPlacer placer = Placer();
            ApplyingRemote = true;
            try
            {
                List<Block> old = new List<Block>(placer.allPlacedBlocks);
                placer.allPlacedBlocks.Clear();
                foreach (Block b in old) if (b != null) DestroyImmediate(b.gameObject);
                foreach (string l in lines) SpawnFromFields(l.Split('|'), 1);
            }
            finally { ApplyingRemote = false; }
            _snapshotReceived = true;
            CoopLog.Write("snapshot applied blocks=" + lines.Count);
        }

        // The client has its own shark, which would eat a different raft. The host's shark is
        // the only one; its bites reach the client through the synced RemoveBlock.
        private void SuppressClientShark()
        {
            if (Time.time < _nextSharkCheck) return;
            _nextSharkCheck = Time.time + 1f;
            foreach (Shark s in FindObjectsOfType<Shark>())
            {
                s.gameObject.SetActive(false);
                if (!_loggedShark) { _loggedShark = true; CoopLog.Write("client: local shark disabled (host owns the shark)"); }
            }
        }

        // ---------------- players ----------------

        private void SendPosition()
        {
            if (!_connected || Time.time < _nextPosSend) return;
            _nextPosSend = Time.time + 0.05f;
            Transform t = GameManager.singleton.player.transform;
            Transform raft = Raft();
            Vector3 lp = raft.InverseTransformPoint(t.position);
            float yaw = t.eulerAngles.y - raft.eulerAngles.y;
            Send("P|" + Fmt.F(lp.x) + "|" + Fmt.F(lp.y) + "|" + Fmt.F(lp.z) + "|" + Fmt.F(yaw));
        }

        private void UpdateAvatar()
        {
            if (!_hasRemote || !_peerReady || !_connected) { if (_remote != null) { Destroy(_remote); _remote = null; } return; }
            Transform raft = Raft();
            Vector3 target = raft.TransformPoint(_remoteLocal);
            if (_remote == null)
            {
                _remote = BuildAvatar();
                _remote.transform.position = target;
                CoopLog.Write("remote avatar spawned");
            }
            Transform rt = _remote.transform;
            if (_friendAnim != null && Time.deltaTime > 0f)
            {
                Vector3 v = (_remoteLocal - _lastRemoteLocal) / Mathf.Max(Time.deltaTime, 0.001f);
                _lastRemoteLocal = _remoteLocal;
                if (v.sqrMagnitude > 0.0001f || _animHold <= 0f) { _remoteVel = Vector3.Lerp(_remoteVel, v, 0.5f); _animHold = 0.12f; }
                _animHold -= Time.deltaTime;
                float hs = new Vector2(_remoteVel.x, _remoteVel.z).magnitude;
                if (_remoteVel.y > 2.5f) _friendAnim.Play("Jump");
                else if (hs > 4.2f) { _friendAnim.Play("Run"); _friendAnim.Speed = Mathf.Clamp(hs / 5.5f, 0.7f, 1.4f); }
                else if (hs > 0.6f) { _friendAnim.Play("Walk"); _friendAnim.Speed = Mathf.Clamp(hs / 2.4f, 0.6f, 1.5f); }
                else { _friendAnim.Play("Idle"); _friendAnim.Speed = 1f; }
            }
            rt.position = Vector3.Lerp(rt.position, target, Mathf.Clamp01(Time.deltaTime * 12f));
            rt.rotation = Quaternion.Slerp(rt.rotation, Quaternion.Euler(0f, raft.eulerAngles.y + _remoteYaw, 0f), Mathf.Clamp01(Time.deltaTime * 12f));
        }

        private GameObject BuildAvatar()
        {
            // Feet sit at the bottom of the player's CharacterController; the synced position is its pivot.
            float feet = -1f;
            CharacterController cc = GameManager.singleton.player.GetComponent<CharacterController>();
            if (cc != null) feet = (cc.center.y - cc.height * 0.5f) * GameManager.singleton.player.transform.lossyScale.y;
            GameObject model = FriendModel.Build(1.75f);
            if (model != null)
            {
                GameObject holder = new GameObject("CoopRemotePlayer");
                model.transform.SetParent(holder.transform, false);
                model.transform.localPosition = new Vector3(0f, feet, 0f);
                _friendAnim = model.GetComponent<FriendAnimator>();
                return holder;
            }
            _friendAnim = null;
            GameObject root = new GameObject("CoopRemotePlayer");
            Color shirt = new Color(0.95f, 0.55f, 0.15f);
            Color skin = new Color(0.93f, 0.76f, 0.6f);
            Part(root, PrimitiveType.Capsule, new Vector3(0f, -0.55f, 0f), new Vector3(0.5f, 0.55f, 0.35f), shirt);
            Part(root, PrimitiveType.Sphere, new Vector3(0f, 0.15f, 0f), new Vector3(0.3f, 0.32f, 0.3f), skin);
            Part(root, PrimitiveType.Cube, new Vector3(0f, 0.18f, 0.15f), new Vector3(0.22f, 0.06f, 0.04f), new Color(0.1f, 0.1f, 0.1f));
            return root;
        }

        private static void Part(GameObject root, PrimitiveType t, Vector3 pos, Vector3 scale, Color c)
        {
            GameObject g = GameObject.CreatePrimitive(t);
            Collider col = g.GetComponent<Collider>();
            if (col != null) Destroy(col);
            g.transform.SetParent(root.transform, false);
            g.transform.localPosition = pos;
            g.transform.localScale = scale;
            g.GetComponent<Renderer>().material.color = c;
        }

        // ---------------- state log + test bot ----------------

        private string Signature(out int count)
        {
            List<string> items = new List<string>();
            foreach (Block b in Placer().allPlacedBlocks)
            {
                if (b == null) continue;
                Vector3 p = b.transform.localPosition;
                items.Add(string.Format(CultureInfo.InvariantCulture, "{0}@{1:F1},{2:F1},{3:F1}", (int)b.type, p.x, p.y, p.z));
            }
            items.Sort(StringComparer.Ordinal);
            count = items.Count;
            uint h = 2166136261;
            foreach (char ch in string.Join(";", items.ToArray())) { h ^= ch; h *= 16777619; }
            return h.ToString("x8");
        }

        private void LogState()
        {
            if (Time.time < _nextStateLog) return;
            _nextStateLog = Time.time + 2f;
            int n; string sig = Signature(out n);
            CoopLog.Write("STATE role=" + _role + " connected=" + _connected + " peerReady=" + _peerReady + " blocks=" + n + " sig=" + sig
                + (_hasRemote ? " remote=" + _remoteLocal : ""));
        }

        private void TestBot()
        {
            bool synced = _connected && _peerReady && (_role == "host" ? _snapshotSent : _snapshotReceived);
            if (!synced) return;
            _testTimer += Time.deltaTime;
            if (_testStep == 0 && _testTimer > 3f) { _testStep = 1;
                if (_role == "client") { Transform pt = GameManager.singleton.player.transform; pt.position += Raft().right * 2f; CoopLog.Write("TEST client stepped 2 m sideways"); } TestPlaceFoundation(_role == "host" ? 0 : 1); }
            else if (_testStep == 1 && _testTimer > 8f)
            {
                _testStep = 2;
                if (_role == "host")
                {
                    if (_lastRemoteSpawned != null) { CoopLog.Write("TEST host removing the client's block via BlockPlacer.RemoveBlock"); Placer().RemoveBlock(_lastRemoteSpawned); }
                    else CoopLog.Write("TEST FAIL host never received the client's block");
                }
            }
            else if (_testStep == 3 && _testTimer > 15f)
            {
                _testStep = 4;
                _moduleTestStart = Time.time;
            }
            else if (_testStep == 4)
            {
                bool all = true;
                for (int i = 0; i < Tests.Count; i++)
                {
                    if (_testsDone.Contains(i)) continue;
                    bool done = false;
                    try { done = Tests[i](Time.time - _moduleTestStart); }
                    catch (Exception e) { CoopLog.Write("TEST module FAIL exception " + e); done = true; }
                    if (done) _testsDone.Add(i); else all = false;
                }
                if (all)
                {
                    _testStep = 5;
                    _shotStart = Time.time;
                    if (_shotDir == null) CoopLog.Write("TEST ALL DONE role=" + _role);
                }
            }
            else if (_testStep == 5 && _shotDir != null)
            {
                if (!IsHost) { _testStep = 6; CoopLog.Write("TEST ALL DONE role=" + _role); return; } // the client died in the World test; its clock is frozen
                if (Shots(Time.time - _shotStart)) { _testStep = 6; CoopLog.Write("TEST ALL DONE role=" + _role); }
            }
            else if (_testStep == 2 && _testTimer > 14f)
            {
                _testStep = 3;
                int n; string sig = Signature(out n);
                if (_remote != null)
                {
                    Transform pt = GameManager.singleton.player.transform;
                    Vector3 d = _remote.transform.position - pt.position; d.y = 0f;
                    if (d.sqrMagnitude > 0.01f) pt.rotation = Quaternion.LookRotation(d);
                }
                CoopLog.Write("TEST FINAL role=" + _role + " blocks=" + n + " sig=" + sig + " remoteSeen=" + _hasRemote);
            }
        }

        // Places a foundation through the game's own BlockPlacer.PlaceBlock, so the hook path runs.
        private void TestPlaceFoundation(int skip)
        {
            BlockPlacer placer = Placer();
            Block proto = placer.GetBlockFromType(BlockType.Foundation);
            foreach (Cost c in proto.buildCost) PlayerInventory.Singleton.AddItem(c.item.index, c.amount);
            Refl.Call(placer, "SelectBlock", proto);
            Block ghost = Refl.Get<Block>(placer, "selectedBlock");
            placer.SetGhostBlockState(true);
            int found = 0;
            List<BlockQuad> quads = new List<BlockQuad>(FindObjectsOfType<BlockQuad>());
            quads.Sort((a, b) => a.transform.position.x.CompareTo(b.transform.position.x) != 0 ? a.transform.position.x.CompareTo(b.transform.position.x) : a.transform.position.z.CompareTo(b.transform.position.z));
            foreach (BlockQuad q in quads)
            {
                if (!q.AcceptsBlock(ghost) || q.GetComponentInParent<Block>() == ghost) continue;
                ghost.transform.position = q.transform.position + ghost.buildOffset;
                ghost.transform.rotation = ghost.prefab.transform.rotation;
                bool occupied = (bool)Refl.Call(placer, "PositionOccupied", ghost);
                if (occupied || !ghost.IsStable()) continue;
                if (found++ < skip) continue;
                CoopLog.Write("TEST placing foundation at " + ghost.transform.localPosition);
                Refl.Call(placer, "PlaceBlock");
                return;
            }
            CoopLog.Write("TEST FAIL no free quad for a foundation");
        }

        // Every 10 s: frames per second, game-level round trip (PING handled on the main thread, so it
        // includes frame time on both sides), and wire traffic in each direction.
        private void BenchTick()
        {
            _benchFrames++;
            float now = Time.realtimeSinceStartup;
            if (_benchWindowStart == 0f) { _benchWindowStart = now; return; }
            float dt = now - _benchWindowStart;
            if (dt < 10f) return;
            long bo = Interlocked.Read(ref _bytesOut), bi = Interlocked.Read(ref _bytesIn), mo = Interlocked.Read(ref _msgsOut), mi = Interlocked.Read(ref _msgsIn);
            string rtt = "na";
            if (_rtts.Count > 0)
            {
                List<float> r = new List<float>(_rtts); r.Sort();
                rtt = string.Format(CultureInfo.InvariantCulture, "{0:F1}/{1:F1}/{2:F1}", r[r.Count / 2], r[Math.Min(r.Count - 1, (int)(r.Count * 0.95f))], r[r.Count - 1]);
            }
            CoopLog.Write(string.Format(CultureInfo.InvariantCulture,
                "BENCH role={0} scene={1} connected={2} fps={3:F1} rtt_ms_p50/p95/max={4} n_rtt={5} out_Bps={6:F0} in_Bps={7:F0} out_mps={8:F1} in_mps={9:F1} blocks={10}",
                _role, SceneManager.GetActiveScene().name, _connected, _benchFrames / dt, rtt, _rtts.Count,
                (bo - _wBytesOut) / dt, (bi - _wBytesIn) / dt, (mo - _wMsgsOut) / dt, (mi - _wMsgsIn) / dt,
                Placer() != null ? Placer().allPlacedBlocks.Count : 0));
            _rtts.Clear(); _benchFrames = 0; _benchWindowStart = now;
            _wBytesOut = bo; _wBytesIn = bi; _wMsgsOut = mo; _wMsgsIn = mi;
        }

        // Screenshot mode (RAFT_COOP_SHOTS=<dir>, with the test bot): a first-person shot of the
        // friend from the player's own camera, then (host) a wide shot of the shared raft.
        private bool Shots(float t)
        {
            Camera main = Camera.main;
            if (_remote == null || main == null) { CoopLog.Write("SHOT skipped (no avatar or camera)"); return true; }
            Vector3 friend = _remote.transform.position;
            Transform raft = Raft();
            Transform cam = main.transform;
            if (_shotPhase == 0)
            {
                // Freeze look scripts and hide the HUD; the game's own camera renders sky and water.
                foreach (MouseLook ml in FindObjectsOfType<MouseLook>()) ml.enabled = false;
                foreach (Canvas cv in FindObjectsOfType<Canvas>()) cv.enabled = false;
                _hideGui = true;
                cam.LookAt(friend + Vector3.up * 0.2f);
                _shotPhase = 1;
            }
            else if (_shotPhase == 1 && t > 0.8f)
            {
                Application.CaptureScreenshot(Path.Combine(_shotDir, _role + "_firstperson.png"));
                CoopLog.Write("SHOT " + _role + "_firstperson");
                _shotPhase = 2;
            }
            else if (_shotPhase == 2 && t > 1.6f)
            {
                foreach (Renderer rr in cam.GetComponentsInChildren<Renderer>()) rr.enabled = false; // first-person arms
                Vector3 center = raft.position + Vector3.up * 0.4f;
                cam.position = center - raft.forward * 4.5f + raft.right * 3.0f + Vector3.up * 2.4f;
                cam.LookAt(center);
                _shotPhase = 3;
            }
            else if (_shotPhase == 3 && t > 2.4f)
            {
                Application.CaptureScreenshot(Path.Combine(_shotDir, _role + "_wide.png"));
                CoopLog.Write("SHOT " + _role + "_wide");
                _shotPhase = 4;
            }
            else if (_shotPhase == 4 && t > 3.2f)
            {
                // Close-up of the friend from the front.
                cam.position = friend + _remote.transform.forward * 2.2f + Vector3.up * 0.5f;
                cam.LookAt(friend - Vector3.up * 0.1f);
                _shotPhase = 5;
            }
            else if (_shotPhase == 5 && t > 4.0f)
            {
                Application.CaptureScreenshot(Path.Combine(_shotDir, _role + "_friend.png"));
                CoopLog.Write("SHOT " + _role + "_friend");
                _shotPhase = 6;
            }
            else if (_shotPhase == 6 && t > 4.8f)
            {
                return true;
            }
            return false;
        }

        // ---------------- GUI ----------------

        private void OnGUI()
        {
            if (_hideGui) return;
            bool inMenu = SceneManager.GetActiveScene().name != "MainScene";
            if (!inMenu)
            {
                GUI.Label(new Rect(10, 10, 600, 22), "Co-op: " + _status + (_role != "off" && _connected && !_peerReady ? " (friend loading)" : ""));
                if (_remote != null && Camera.main != null)
                {
                    Vector3 sp = Camera.main.WorldToScreenPoint(_remote.transform.position + Vector3.up * 0.5f);
                    if (sp.z > 0) GUI.Label(new Rect(sp.x - 30, Screen.height - sp.y - 20, 80, 22), "Friend");
                }
                return;
            }
            GUILayout.BeginArea(new Rect(10, 10, 320, 190), GUI.skin.box);
            GUILayout.Label("Co-op (2 players): " + _status);
            if (_role == "host") GUILayout.Label("Your IP for your friend: " + LocalIp());
            if (_role == "off")
            {
                GUILayout.BeginHorizontal(); GUILayout.Label("Port", GUILayout.Width(60)); _portField = GUILayout.TextField(_portField, 6); GUILayout.EndHorizontal();
                if (GUILayout.Button("Host (then start or load a game)")) { int p; if (int.TryParse(_portField, out p)) _port = p; StartHost(); }
                GUILayout.BeginHorizontal(); GUILayout.Label("Host IP", GUILayout.Width(60)); _ipField = GUILayout.TextField(_ipField, 64); GUILayout.EndHorizontal();
                if (GUILayout.Button("Join")) { int p; if (!int.TryParse(_portField, out p)) p = 7777; StartClient(_ipField.Trim(), p); }
            }
            else if (GUILayout.Button("Stop co-op")) StopNet();
            GUILayout.EndArea();
        }

        private string _localIp;
        private string LocalIp()
        {
            if (_localIp != null) return _localIp;
            try
            {
                // No packet is sent: connecting a UDP socket only picks the outgoing interface.
                using (Socket so = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp))
                {
                    so.Connect("8.8.8.8", 53);
                    _localIp = ((IPEndPoint)so.LocalEndPoint).Address.ToString();
                }
            }
            catch { _localIp = "unknown (check System Settings > Wi-Fi)"; }
            return _localIp;
        }

        private void OnApplicationQuit() { StopNet(); CoopLog.Write("quit"); }
    }
}
