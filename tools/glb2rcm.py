#!/usr/bin/env python3
"""Convert a skinned, animated .glb into the mod's simple model format (.rcm) + texture (.png).

The game's Mono runtime (.NET 2.0) has no JSON or glTF reader, so the model is converted
offline. Standard library only.

  python3 -I tools/glb2rcm.py <in.glb> <out.rcm> <out.png> --clips Idle=Unarmed_Idle,Walk=Walking_A,Run=Running_A
          [--skip Knife,Knife_Offhand,1H_Crossbow,2H_Crossbow,Throwable] [--fps 30]

Coordinates are converted from glTF (right-handed) to Unity (left-handed) by mirroring X.

.rcm layout (little-endian; str = int32 length + UTF-8 bytes):
  "RCM1"
  int32 J; J x { str name; int32 parent; float t[3]; float r[4] (x,y,z,w); float s[3]; float bindpose[16] (row-major) }
  int32 M; M x { str name; int32 skinned; int32 attachJoint; float t[3]; float r[4]; float s[3];
                 int32 V; float pos[V*3]; float nrm[V*3]; float uv[V*2];
                 if skinned: int32 bone[V*4]; float weight[V*4];
                 int32 I; int32 idx[I] }
  int32 C; C x { str name; float fps; int32 F; F x J x { float t[3]; float r[4]; float s[3] } }
  optional: "YAW0" float yawDegrees
"""
import argparse, json, math, struct, sys

def load(path):
    d = open(path, 'rb').read()
    assert d[:4] == b'glTF'
    off, js, binc = 12, None, None
    while off < len(d):
        ln, typ = struct.unpack_from('<I4s', d, off)
        chunk = d[off + 8: off + 8 + ln]
        if typ == b'JSON': js = json.loads(chunk)
        elif typ == b'BIN\x00': binc = chunk
        off += 8 + ln
    return js, binc

CT = {5126: ('f', 4), 5125: ('I', 4), 5123: ('H', 2), 5121: ('B', 1), 5122: ('h', 2), 5120: ('b', 1)}
NC = {'SCALAR': 1, 'VEC2': 2, 'VEC3': 3, 'VEC4': 4, 'MAT4': 16}

def accessor(js, binc, i):
    a = js['accessors'][i]; bv = js['bufferViews'][a['bufferView']]
    fmt, size = CT[a['componentType']]; n = NC[a['type']]
    stride = bv.get('byteStride', size * n)
    base = bv.get('byteOffset', 0) + a.get('byteOffset', 0)
    out = []
    for k in range(a['count']):
        v = struct.unpack_from('<' + fmt * n, binc, base + k * stride)
        if a.get('normalized'):
            v = tuple(x / {'B': 255.0, 'H': 65535.0, 'b': 127.0, 'h': 32767.0}[fmt] for x in v)
        out.append(v)
    return out

def qmul(a, b):
    ax, ay, az, aw = a; bx, by, bz, bw = b
    return (aw*bx + ax*bw + ay*bz - az*by, aw*by - ax*bz + ay*bw + az*bx, aw*bz + ax*by - ay*bx + az*bw, aw*bw - ax*bx - ay*by - az*bz)

def slerp(a, b, t):
    d = sum(x*y for x, y in zip(a, b))
    if d < 0: b = tuple(-x for x in b); d = -d
    if d > 0.9995:
        r = tuple(x + (y - x) * t for x, y in zip(a, b))
    else:
        th = math.acos(d); s = math.sin(th)
        r = tuple((math.sin((1 - t) * th) * x + math.sin(t * th) * y) / s for x, y in zip(a, b))
    n = math.sqrt(sum(x*x for x in r)); return tuple(x / n for x in r)

# glTF -> Unity: mirror X
def cv_t(t): return (-t[0], t[1], t[2])
def cv_r(r): return (r[0], -r[1], -r[2], r[3])
def cv_m(m):  # glTF column-major MAT4 -> Unity row-major, mirrored: M' = S M S
    rows = [[m[c * 4 + r] for c in range(4)] for r in range(4)]
    S = [-1, 1, 1, 1]
    return [rows[r][c] * S[r] * S[c] for r in range(4) for c in range(4)]

def sample(times, vals, t, interp, is_rot):
    if t <= times[0]: return vals[0]
    if t >= times[-1]: return vals[-1]
    for k in range(len(times) - 1):
        if times[k] <= t <= times[k + 1]:
            if interp == 'STEP': return vals[k]
            u = (t - times[k]) / (times[k + 1] - times[k])
            if is_rot: return slerp(vals[k], vals[k + 1], u)
            return tuple(x + (y - x) * u for x, y in zip(vals[k], vals[k + 1]))

def main():
    ap = argparse.ArgumentParser()
    ap.add_argument('glb'); ap.add_argument('rcm'); ap.add_argument('png')
    ap.add_argument('--clips', required=True); ap.add_argument('--skip', default=''); ap.add_argument('--fps', type=float, default=30)
    ap.add_argument('--texture', help='use this png instead of the embedded image')
    ap.add_argument('--yaw', type=float, default=0.0, help='degrees to turn the model so it faces +Z in Unity')
    a = ap.parse_args()
    js, binc = load(a.glb)
    nodes = js['nodes']; skip = set(filter(None, a.skip.split(',')))
    parent = {}
    for i, n in enumerate(nodes):
        for c in n.get('children', []): parent[c] = i
    # joints = every non-mesh node, in an order where parents come first
    order = []
    def walk(i):
        if 'mesh' not in nodes[i]:
            order.append(i)
            for c in nodes[i].get('children', []): walk(c)
    for r in js['scenes'][js.get('scene', 0)]['nodes']: walk(r)
    jidx = {n: k for k, n in enumerate(order)}
    skin = js['skins'][0]
    ibm = accessor(js, binc, skin['inverseBindMatrices'])
    bind = {skin['joints'][k]: cv_m(ibm[k]) for k in range(len(skin['joints']))}
    ident = [1.0 if r == c else 0.0 for r in range(4) for c in range(4)]
    def trs(n):
        return (tuple(n.get('translation', (0, 0, 0))), tuple(n.get('rotation', (0, 0, 0, 1))), tuple(n.get('scale', (1, 1, 1))))
    out = bytearray(b'RCM1')
    def s_(x): b = x.encode(); out.extend(struct.pack('<i', len(b)) + b)
    def f_(*v): out.extend(struct.pack('<%df' % len(v), *v))
    def i_(*v): out.extend(struct.pack('<%di' % len(v), *v))
    i_(len(order))
    for n in order:
        t, r, s = trs(nodes[n])
        s_(nodes[n]['name']); i_(jidx.get(parent.get(n, -1), -1)); f_(*cv_t(t)); f_(*cv_r(r)); f_(*s); f_(*bind.get(n, ident))
    meshes = [i for i, n in enumerate(nodes) if 'mesh' in n and n['name'] not in skip]
    i_(len(meshes))
    for mi in meshes:
        n = nodes[mi]; prim = js['meshes'][n['mesh']]['primitives'][0]; at = prim['attributes']
        skinned = 'skin' in n
        s_(n['name']); i_(1 if skinned else 0); i_(-1 if skinned else jidx[parent[mi]])
        t, r, sc = trs(n); f_(*cv_t(t)); f_(*cv_r(r)); f_(*sc)
        pos = accessor(js, binc, at['POSITION']); nrm = accessor(js, binc, at['NORMAL']); uv = accessor(js, binc, at['TEXCOORD_0'])
        i_(len(pos))
        for p in pos: f_(*cv_t(p))
        for p in nrm: f_(*cv_t(p))
        for p in uv: f_(p[0], 1.0 - p[1])
        if skinned:
            jn = accessor(js, binc, at['JOINTS_0']); wt = accessor(js, binc, at['WEIGHTS_0'])
            sj = js['skins'][n['skin']]['joints']
            for q in jn: i_(*[jidx[sj[x]] for x in q])
            for w in wt:
                tot = sum(w) or 1.0; f_(*[x / tot for x in w])
        idx = [x[0] for x in accessor(js, binc, prim['indices'])]
        tri = []
        for k in range(0, len(idx), 3): tri += [idx[k], idx[k + 2], idx[k + 1]]  # mirror flips winding
        i_(len(tri)); i_(*tri)
    anims = {an['name']: an for an in js['animations']}
    clips = [c.split('=') for c in a.clips.split(',')]
    i_(len(clips))
    for name, src in clips:
        an = anims[src]
        ch = {}
        dur = 0.0
        for c in an['channels']:
            smp = an['samplers'][c['sampler']]
            tm = [x[0] for x in accessor(js, binc, smp['input'])]; vs = accessor(js, binc, smp['output'])
            ch[(c['target']['node'], c['target']['path'])] = (tm, vs, smp.get('interpolation', 'LINEAR'))
            dur = max(dur, tm[-1])
        F = max(2, int(round(dur * a.fps)) + 1)
        s_(name); f_(a.fps); i_(F)
        for k in range(F):
            t = min(dur, k / a.fps)
            for n in order:
                bt, br, bs = trs(nodes[n])
                def g(path, default, rot=False):
                    c = ch.get((n, path))
                    return sample(c[0], c[1], t, c[2], rot) if c else default
                f_(*cv_t(g('translation', bt))); f_(*cv_r(g('rotation', br, True))); f_(*g('scale', bs))
        print('clip', name, '<-', src, 'frames', F, 'duration %.2f' % dur)
    out.extend(b'YAW0'); f_(a.yaw)
    open(a.rcm, 'wb').write(out)
    if a.texture:
        open(a.png, 'wb').write(open(a.texture, 'rb').read())
    else:
        img = js['images'][0]; bv = js['bufferViews'][img['bufferView']]
        open(a.png, 'wb').write(binc[bv.get('byteOffset', 0): bv.get('byteOffset', 0) + bv['byteLength']])
    print('joints', len(order), 'meshes', len(meshes), 'bytes', len(out))

if __name__ == '__main__':
    main()
