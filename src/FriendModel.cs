// Loads the friend's character model (assets/friend.rcm + friend.png, made by tools/glb2rcm.py)
// and plays its clips. Model: "Animated Human" by Quaternius, CC0.
using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using UnityEngine;

namespace CoopMod
{
    public class FriendClip
    {
        public string Name;
        public float Fps;
        public Vector3[,] T; public Quaternion[,] R; public Vector3[,] S; // [frame, joint]
        public int Frames { get { return T.GetLength(0); } }
        public float Length { get { return (Frames - 1) / Fps; } }
    }

    public static class FriendModel
    {
        private static byte[] _rcm, _png;
        private static bool _tried;

        public static string AssetDir()
        {
            string dll = typeof(FriendModel).Assembly.Location;
            return Path.Combine(Path.GetDirectoryName(dll), "CoopModAssets");
        }

        // Returns null if the model files are missing or broken; the caller falls back to the
        // simple primitive avatar.
        public static GameObject Build(float height)
        {
            try
            {
                if (!_tried)
                {
                    _tried = true;
                    string d = AssetDir();
                    string rp = Path.Combine(d, "friend.rcm"), pp = Path.Combine(d, "friend.png");
                    if (File.Exists(rp) && File.Exists(pp)) { _rcm = File.ReadAllBytes(rp); _png = File.ReadAllBytes(pp); }
                    else CoopLog.Write("friend model not found in " + d + ", using simple avatar");
                }
                if (_rcm == null) return null;
                return Parse(height);
            }
            catch (Exception e) { CoopLog.Write("friend model failed: " + e); _rcm = null; return null; }
        }

        private static string Str(BinaryReader r) { int n = r.ReadInt32(); return Encoding.UTF8.GetString(r.ReadBytes(n)); }
        private static Vector3 V3(BinaryReader r) { return new Vector3(r.ReadSingle(), r.ReadSingle(), r.ReadSingle()); }
        private static Quaternion Q(BinaryReader r) { return new Quaternion(r.ReadSingle(), r.ReadSingle(), r.ReadSingle(), r.ReadSingle()); }

        private static GameObject Parse(float height)
        {
            BinaryReader r = new BinaryReader(new MemoryStream(_rcm));
            if (Encoding.ASCII.GetString(r.ReadBytes(4)) != "RCM1") throw new Exception("bad magic");

            GameObject root = new GameObject("CoopFriend");
            GameObject model = new GameObject("Model");
            model.transform.SetParent(root.transform, false);

            int J = r.ReadInt32();
            Transform[] joints = new Transform[J];
            Matrix4x4[] bind = new Matrix4x4[J];
            for (int j = 0; j < J; j++)
            {
                string name = Str(r); int parent = r.ReadInt32();
                Vector3 t = V3(r); Quaternion q = Q(r); Vector3 s = V3(r);
                Matrix4x4 m = new Matrix4x4();
                for (int k = 0; k < 16; k++) m[k / 4, k % 4] = r.ReadSingle();
                bind[j] = m;
                Transform jt = new GameObject(name).transform;
                jt.SetParent(parent >= 0 ? joints[parent] : model.transform, false);
                jt.localPosition = t; jt.localRotation = q; jt.localScale = s;
                joints[j] = jt;
            }

            Texture2D tex = new Texture2D(2, 2);
            tex.LoadImage(_png);
            tex.filterMode = FilterMode.Bilinear;
            Material mat = NewMaterial(tex);

            int M = r.ReadInt32();
            float minY = float.MaxValue, maxY = float.MinValue;
            for (int mi = 0; mi < M; mi++)
            {
                string name = Str(r); bool skinned = r.ReadInt32() == 1; int attach = r.ReadInt32();
                Vector3 t = V3(r); Quaternion q = Q(r); Vector3 sc = V3(r);
                int V = r.ReadInt32();
                Vector3[] pos = new Vector3[V], nrm = new Vector3[V]; Vector2[] uv = new Vector2[V];
                for (int i = 0; i < V; i++) pos[i] = V3(r);
                for (int i = 0; i < V; i++) nrm[i] = V3(r);
                for (int i = 0; i < V; i++) uv[i] = new Vector2(r.ReadSingle(), r.ReadSingle());
                BoneWeight[] bw = null;
                if (skinned)
                {
                    bw = new BoneWeight[V];
                    int[] bi = new int[V * 4];
                    for (int i = 0; i < V * 4; i++) bi[i] = r.ReadInt32();
                    for (int i = 0; i < V; i++)
                    {
                        bw[i].boneIndex0 = bi[i * 4]; bw[i].boneIndex1 = bi[i * 4 + 1]; bw[i].boneIndex2 = bi[i * 4 + 2]; bw[i].boneIndex3 = bi[i * 4 + 3];
                        bw[i].weight0 = r.ReadSingle(); bw[i].weight1 = r.ReadSingle(); bw[i].weight2 = r.ReadSingle(); bw[i].weight3 = r.ReadSingle();
                    }
                    foreach (Vector3 p in pos) { minY = Mathf.Min(minY, p.y); maxY = Mathf.Max(maxY, p.y); }
                }
                int I = r.ReadInt32();
                int[] idx = new int[I];
                for (int i = 0; i < I; i++) idx[i] = r.ReadInt32();

                Mesh mesh = new Mesh();
                mesh.name = name;
                mesh.vertices = pos; mesh.normals = nrm; mesh.uv = uv; mesh.triangles = idx;
                GameObject go = new GameObject(name);
                if (skinned)
                {
                    go.transform.SetParent(model.transform, false);
                    mesh.boneWeights = bw;
                    mesh.bindposes = bind;
                    mesh.RecalculateBounds();
                    SkinnedMeshRenderer smr = go.AddComponent<SkinnedMeshRenderer>();
                    smr.sharedMesh = mesh; smr.bones = joints; smr.sharedMaterial = mat;
                    smr.rootBone = joints[0];
                    smr.updateWhenOffscreen = true;
                }
                else
                {
                    go.transform.SetParent(joints[attach], false);
                    go.transform.localPosition = t; go.transform.localRotation = q; go.transform.localScale = sc;
                    mesh.RecalculateBounds();
                    go.AddComponent<MeshFilter>().sharedMesh = mesh;
                    go.AddComponent<MeshRenderer>().sharedMaterial = mat;
                }
            }

            int C = r.ReadInt32();
            Dictionary<string, FriendClip> clips = new Dictionary<string, FriendClip>();
            for (int c = 0; c < C; c++)
            {
                FriendClip clip = new FriendClip { Name = Str(r), Fps = r.ReadSingle() };
                int F = r.ReadInt32();
                clip.T = new Vector3[F, J]; clip.R = new Quaternion[F, J]; clip.S = new Vector3[F, J];
                for (int f = 0; f < F; f++)
                    for (int j = 0; j < J; j++) { clip.T[f, j] = V3(r); clip.R[f, j] = Q(r); clip.S[f, j] = V3(r); }
                clips[clip.Name] = clip;
            }

            float yaw = 0f;
            if (r.BaseStream.Length - r.BaseStream.Position >= 8 && Encoding.ASCII.GetString(r.ReadBytes(4)) == "YAW0") yaw = r.ReadSingle();
            // Scale to the requested height, feet at the root's origin.
            float h = Mathf.Max(0.01f, maxY - minY);
            float k2 = height / h;
            model.transform.localScale = Vector3.one * k2;
            model.transform.localPosition = new Vector3(0f, -minY * k2, 0f);
            model.transform.localRotation = Quaternion.Euler(0f, yaw, 0f);

            FriendAnimator anim = root.AddComponent<FriendAnimator>();
            anim.Init(joints, clips);
            CoopLog.Write("friend model built: joints=" + J + " meshes=" + M + " clips=" + C + " scale=" + k2.ToString("0.###"));
            return root;
        }

        private static Material NewMaterial(Texture2D tex)
        {
            // The Standard shader is in the build (primitives use it); borrow it from a primitive.
            GameObject tmp = GameObject.CreatePrimitive(PrimitiveType.Cube);
            Shader sh = tmp.GetComponent<Renderer>().sharedMaterial.shader;
            UnityEngine.Object.Destroy(tmp);
            Material m = new Material(sh);
            m.mainTexture = tex;
            m.color = Color.white;
            if (m.HasProperty("_Glossiness")) m.SetFloat("_Glossiness", 0.15f);
            return m;
        }
    }

    // Plays one looping clip at a time with a short cross-fade.
    public class FriendAnimator : MonoBehaviour
    {
        private Transform[] _joints;
        private Dictionary<string, FriendClip> _clips;
        private FriendClip _cur, _prev;
        private float _t, _prevT, _blend = 1f;
        public float Speed = 1f;

        public void Init(Transform[] joints, Dictionary<string, FriendClip> clips)
        {
            _joints = joints; _clips = clips;
            Play("Idle");
        }

        public string Current { get { return _cur != null ? _cur.Name : ""; } }

        public void Play(string name)
        {
            FriendClip c;
            if (!_clips.TryGetValue(name, out c) || c == _cur) return;
            _prev = _cur; _prevT = _t; _cur = c; _t = 0f; _blend = _prev == null ? 1f : 0f;
        }

        private void LateUpdate()
        {
            if (_cur == null) return;
            _t += Time.deltaTime * Speed;
            _prevT += Time.deltaTime * Speed;
            _blend = Mathf.Min(1f, _blend + Time.deltaTime / 0.2f);
            for (int j = 0; j < _joints.Length; j++)
            {
                Vector3 t; Quaternion q; Vector3 s;
                Sample(_cur, _t, j, out t, out q, out s);
                if (_blend < 1f && _prev != null)
                {
                    Vector3 t0; Quaternion q0; Vector3 s0;
                    Sample(_prev, _prevT, j, out t0, out q0, out s0);
                    t = Vector3.Lerp(t0, t, _blend); q = Quaternion.Slerp(q0, q, _blend); s = Vector3.Lerp(s0, s, _blend);
                }
                Transform jt = _joints[j];
                jt.localPosition = t; jt.localRotation = q; jt.localScale = s;
            }
        }

        private static void Sample(FriendClip c, float time, int j, out Vector3 t, out Quaternion q, out Vector3 s)
        {
            float len = Mathf.Max(0.001f, c.Length);
            float ft = (time % len) * c.Fps;
            int a = Mathf.Clamp((int)ft, 0, c.Frames - 1), b = Mathf.Min(a + 1, c.Frames - 1);
            float u = ft - a;
            t = Vector3.Lerp(c.T[a, j], c.T[b, j], u);
            q = Quaternion.Slerp(c.R[a, j], c.R[b, j], u);
            s = Vector3.Lerp(c.S[a, j], c.S[b, j], u);
        }
    }
}
