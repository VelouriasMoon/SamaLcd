"""Collapse Dotfuscator control-flow noise in ilspycmd output so state machines are readable.

usage: python clean.py file.cs [start_line end_line]
Transitions `num = N; num2 = num; continue;` become `→N`.
"""
import re, sys

path = sys.argv[1]
lines = open(path, encoding='utf-8').read().split('\n')
if len(sys.argv) >= 4:
    lines = lines[int(sys.argv[2]) - 1:int(sys.argv[3])]
text = '\n'.join(lines)

V = r'num\d*'
# opaque predicate blocks: short numX = K; short numY = numX; numX = K; switch (numY == numX) { case false: case true: ... }
text = re.sub(r'\n\s*if \(' + V + r' [!=]= 0\)\s*\n\s*\{\s*\n\s*\}', '', text)
text = re.sub(r'\n\s*_ = ' + V + ';', '', text)
# transitions
text = re.sub(r'(' + V + r') = (-?\d+);\s*\n\s*(' + V + r') = \1;\s*\n\s*continue;', r'→\2', text)
text = re.sub(r'(' + V + r') = (-?\d+);\s*\n\s*(' + V + r') = \1;', r'state=\2', text)
text = re.sub(r'(' + V + r') = (-?\d+);\s*\n\s*continue;', r'→\2', text)
# drop lines that are only braces
out = []
for l in text.split('\n'):
    s = l.strip()
    if s in ('{', '}', '};', 'break;', 'continue;'):
        continue
    out.append(l.replace('\t', '  '))
sys.stdout.reconfigure(encoding='utf-8')
print('\n'.join(out))
