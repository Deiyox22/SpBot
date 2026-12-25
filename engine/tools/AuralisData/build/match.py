from pair import *
import numpy as np, re
from scipy.optimize import linear_sum_assignment as LSA
# nested messages belong to the block of their top one
def topO(k):
    while not O[k]['top']: k=k.rsplit('.',1)[0]
    return k
def topW(k): return re.split(r'\+',k)[0]
kidsO=collections.defaultdict(list); kidsW=collections.defaultdict(list)
for k in O: kidsO[topO(k)].append(k)
for k in W: kidsW[topW(k)].append(k)
refO=collections.defaultdict(list); refW=collections.defaultdict(list)
def base(t): return (t[1:] if t[0]=='R' and len(t)>1 else t)
for D,ref in((O,refO),(W,refW)):
    for k,v in D.items():
        for f in v['fields']:
            b=base(f[2])
            if b.startswith('M:'): ref[b[2:]].append((k,t:=f[2][0]=='R',f[3]))
B=[]; bi={}
for i,(f,ks,ns) in enumerate(blocks):
    a=[x for k in ks for x in kidsO[k]]; b=[x for k in ns for x in kidsW[k]]
    B.append((f,a,b))
sim={}
def ts(x,y):
    rx,ry=x[0]=='R' and len(x)>1,y[0]=='R' and len(y)>1
    if rx!=ry: return 0
    x,y=base(x),base(y)
    if x[:2]=='M:' and y[:2]=='M:': return .3+.7*sim.get((x[2:],y[2:]),0)
    if x[:2]=='E:' and y[:2]=='E:':
        a,b=len(oldenum.get(x[2:],())),len(enum.get(y[2:],())); return 1 if a==b else .6
    if x[:3]=='map' and y[:3]=='map': return 1
    return 1 if x==y else 0
def fm(fo,fw):
    if not fo or not fw: return 0,[]
    M=np.array([[ts(a[2],b[2])*(1 if a[3]==b[3] else .55) for b in fw] for a in fo]); r,c=LSA(-M); return M[r,c].sum(),list(zip(r,c,M[r,c]))
def run():
    global sim
    for it in range(7):
        ns={}
        for f,a,b in B:
            for x in a:
                fo=O[x]['fields']
                for y in b:
                    fw=W[y]['fields']
                    if O[x]['top']!=W[y]['top']: continue
                    s=1.0 if not fo and not fw else fm(fo,fw)[0]/max(len(fo),len(fw),1)
                    if len(fo)>len(fw) and fw: s=max(s,fm(fo,fw)[0]/len(fw)*(.93**(len(fo)-len(fw))))
                    if it:
                        ro,rw=refO[x],refW[y]
                        if ro or rw:
                            if ro and rw:
                                u=np.array([[ (prev.get((p[0],q[0]),0))*(1 if p[1]==q[1] else .4) for q in rw] for p in ro]); r,c=LSA(-u); z=u[r,c].sum()/max(len(ro),len(rw))
                            else: z=0
                            s=.6*s+.4*z
                    ns[(x,y)]=s
        prev=ns; sim=ns
run()
pairs={}; margin={}
for f,a,b in B:
    if not a or not b: continue
    M=np.array([[sim.get((x,y),-1)+1e-6*0 for y in b] for x in a]); r,c=LSA(-M)
    for i,j in zip(r,c):
        pairs[a[i]]=b[j]
        # alternatives as good
        margin[a[i]]=(M[i,j],[(b[q],round(float(M[i,q]),2)) for q in np.argsort(-M[i])[:6] if M[i,q]>M[i,j]-.03 and q!=j])
import pickle; pickle.dump((pairs,margin,sim),open('pairs.pkl','wb'))
