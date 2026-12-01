import re, sys, os

src, dst = sys.argv[1], sys.argv[2]
BS = chr(92)


def dec(s, k):
    n = (974852029 + k + 154) & 0xFFFFFFFF
    out = []
    for ch in s:
        c = ord(ch)
        lo = ((c & 0xFF) ^ n) & 0xFF
        n += 1
        hi = ((c >> 8) ^ n) & 0xFF
        n += 1
        out.append(chr((lo << 8) | hi))
    return ''.join(out)


SIMPLE = {'n': '\n', 't': '\t', 'r': '\r', '0': '\0', '"': '"', BS: BS, "'": "'", 'a': '\a', 'b': '\b', 'f': '\f', 'v': '\v'}
esc = re.compile(re.escape(BS) + r'(u[0-9a-fA-F]{4}|x[0-9a-fA-F]{1,4}|.)')


def unesc(s):
    def r(m):
        g = m.group(1)
        if g[0] in 'ux' and len(g) > 1:
            return chr(int(g[1:], 16))
        return SIMPLE.get(g, g)
    return esc.sub(r, s)


def reesc(s):
    o = []
    for ch in s:
        if ch == BS: o.append(BS + BS)
        elif ch == '"': o.append(BS + '"')
        elif ch == '\n': o.append(BS + 'n')
        elif ch == '\r': o.append(BS + 'r')
        elif ch == '\t': o.append(BS + 't')
        elif ord(ch) < 32: o.append(BS + 'u%04x' % ord(ch))
        else: o.append(ch)
    return ''.join(o)


call = re.compile(r'(?:global::)?品\.b\("((?:[^"' + re.escape(BS) + r']|' + re.escape(BS) + r'.)*)", (a_|-?\d+)\)')
akey = re.compile(r'int a_ = (-?\d+);')
cnt = 0
for root, _, files in os.walk(src):
    for f in files:
        if not f.endswith('.cs'):
            continue
        p = os.path.join(root, f)
        lines = open(p, encoding='utf-8-sig').read().split('\n')
        cur = None
        for i, l in enumerate(lines):
            m = akey.search(l)
            if m:
                cur = int(m.group(1))

            def rep(m):
                global cnt
                k = cur if m.group(2) == 'a_' else int(m.group(2))
                if k is None:
                    return m.group(0)
                cnt += 1
                return '"' + reesc(dec(unesc(m.group(1)), k)) + '"'
            lines[i] = call.sub(rep, l)
        out = os.path.join(dst, os.path.relpath(p, src))
        os.makedirs(os.path.dirname(out), exist_ok=True)
        open(out, 'w', encoding='utf-8').write('\n'.join(lines))
print('decoded', cnt)
