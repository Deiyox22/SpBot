import re,sys
sys.argv=['x']
from sig import *
import pickle,glob
pairs,margin,sim=pickle.load(open('pairs.pkl','rb'))
src=''.join(open(f,encoding='utf-8').read() for f in glob.glob('C:/Users/antho/Desktop/Els Tech/botdofus/SpBot/engine/src/A2B.Auralis/[TUPR]*.cs'))
words=set(re.findall(r'[A-Z]\w+',src)); used=[k for k in old if 'server.game' in k and k.split('.')[-1] in words and old[k]['top']]
todo=list(used); seen=set(used)
while todo:
    for f in old[todo.pop()]['fields']:
        b=f[2][1:] if f[2][0]=='R' and len(f[2])>1 else f[2]
        if b[:2]=='M:' and b[2:] not in seen: pass
amb=0
print(len(used))
for k in sorted(used,key=lambda k:(old[k]['file'],k)):
    s,alt=margin.get(k,(0,[])); w=pairs.get(k)
    fo=[f'{f[1]}:{f[2].split(".")[-1] if ":" in f[2] else f[2]}{"*" if f[3] else ""}' for f in old[k]['fields']]
    fw=[f'{f[0]}:{f[2].replace("Il2Cpp.","")}{"*" if f[3] else ""}' for f in new[w]['fields']] if w else None
    print(('== ' if not alt and s>.9 else '?? '),k.split('.')[-1],round(float(s),2),'->',(w or '')[7:],'| alt',[(a[7:],b) for a,b in alt]); print('     ',fo); print('     ',fw)
