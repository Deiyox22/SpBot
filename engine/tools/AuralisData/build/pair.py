from sig import *
import collections,sys
O={k:v for k,v in old.items() if 'server.game' in k}; W={k:v for k,v in new.items() if v['game']}
def enumsig(m): return 'e%d:%s'%(len(m),','.join(map(str,sorted(b for _,b in m))[:0]) if 0 else 'e%d'%len(m))
def h(D,E):
    H={k:0 for k in D}
    def step(H):
        r={}
        for k,v in D.items():
            fs=[]
            for f in v['fields']:
                t=f[2]; pre='R' if t[0]=='R' and len(t)>1 else ''
                b=t[1:] if pre else t
                if b.startswith('M:'): b='M%s'%(H.get(b[2:],'x'))
                elif b.startswith('E:'): b='E'
                elif b.startswith('map'): b='map'
                fs.append(pre+b+('*' if f[3] else ''))
            r[k]=hash(tuple(sorted(fs)))
        return r
    L=[]
    for _ in range(4): H=step(H); L.append(H)
    return L
HO,HW=h(O,oldenum),h(W,enum)
order=sorted((k for k,v in O.items() if v['top']),key=lambda k:O[k]['obf'])
files=[]; 
for k in order:
    if not files or files[-1][0]!=O[k]['file']: files.append((O[k]['file'],[]))
    files[-1][1].append(k)
seq=sorted((k for k in W if W[k]['top']),key=lambda k:W[k]['token'])
n=len(seq)
def score(ks,ns):
    s=0
    for lvl,w in((0,1),(1,2),(3,4)):
        a=collections.Counter(HO[lvl][k] for k in ks); b=collections.Counter(HW[lvl][k] for k in ns)
        for q,c in (a&b).items():
            s+=c*w
    return s
# rarity weights
rar=collections.Counter(HW[1][k] for k in seq)
import math
def sc(ks,lo,hi,cache={}):
    a=collections.Counter(HO[3][k] for k in ks); a0=collections.Counter(HO[0][k] for k in ks)
    return a,a0
INF=-1e9
rar3=collections.Counter(HW[3][k] for k in seq); rar0=collections.Counter(HW[0][k] for k in seq)
best=[INF]*(n+1); best[0]=0; back=[]
for f,ks in files:
    a=collections.Counter(HO[3][k] for k in ks); a0=collections.Counter(HO[0][k] for k in ks)
    nb=[INF]*(n+1); bk=[-1]*(n+1); m=len(ks)
    for i in range(n+1):
        if best[i]==INF: continue
        c=collections.Counter(); c0=collections.Counter(); s=0
        for L in range(0,min(n-i,m*2+15)+1):
            if L:
                k=seq[i+L-1]; q=HW[3][k]; q0=HW[0][k]
                if c[q]<a[q]: s+=3/ (rar3[q]**.5)
                if c0[q0]<a0[q0]: s+=1/(rar0[q0]**.5)
                c[q]+=1; c0[q0]+=1
            v=best[i]+s-0.05*abs(L-m)
            if v>nb[i+L]: nb[i+L]=v; bk[i+L]=i
    best=nb; back.append(bk)
j=n; blocks=[]
for (f,ks),bk in zip(files[::-1],back[::-1]):
    i=bk[j]; blocks.append((f,ks,seq[i:j])); j=i
blocks.reverse()
if __name__=='__main__':
    print('score',best[n],'start',j)
    for f,ks,ns in blocks: 
        a=collections.Counter(HO[3][k] for k in ks); b=collections.Counter(HW[3][k] for k in ns)
        print(f[5:-6],len(ks),len(ns),'same',sum((a&b).values()),ns[0][7:] if ns else '',ns[-1][7:] if ns else '')
