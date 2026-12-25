import struct,json,re
d=open('E:/Auralis/Client/Dofus_Data/il2cpp_data/Metadata/global-metadata.dat','rb').read()
h=struct.unpack('<100I',d[:400]); sec=lambda i:h[2+3*i:5+3*i]
So=sec(2)[0]
def st(i):
    e=d.index(b'\0',So+i); return d[So+i:e].decode('utf8','replace')
def cu(p):
    b=d[p]
    if b<128: return b
    if b&0xC0==0x80: return ((b&0x3f)<<8)|d[p+1]
    if b&0xE0==0xC0: return ((b&0x1f)<<24)|d[p+1]<<16|d[p+2]<<8|d[p+3]
    if b==0xF0: return struct.unpack('<I',d[p+1:p+5])[0]
    return {0xFE:0xFFFFFFFE,0xFF:0xFFFFFFFF}[b]
def ci(p):
    e=cu(p)
    if e==0xFFFFFFFF: return -2**31
    n=e&1; e>>=1
    return -(e+1) if n else e
dv={}
o,s,n=sec(7); dd=sec(8)[0]
for i in range(n):
    f,t,x=struct.unpack_from('<Iii',d,o+12*i); dv[f]=x
fo=sec(11)[0]; to,_,tn=sec(19)
T=[]
for i in range(tn):
    v=struct.unpack_from('<IIiiiHI8i8HII',d,to+82*i); T.append(v)
imgs=[]
io,_,inn=sec(20)
for i in range(inn):
    v=struct.unpack_from('<9I',d,io+36*i); imgs.append((st(v[0]),v))
print([x for x in imgs if 'Protocol' in x[0]])
types=json.load(open('types.json')); by={x['name']:x for x in types}
byname={}
for i,v in enumerate(T): byname.setdefault(st(v[0]),[]).append(i)
def fields(i):
    v=T[i]; fs=v[7]; c=v[17]; return [(st(struct.unpack_from('<I',d,fo+12*(fs+k))[0]), fs+k) for k in range(c)]
out={}
bad=0
for x in types:
    if x['kind']=='enum': continue
    short=re.split(r'[+.]',x['name'])[-1]
    nat=x['nat']
    cand=[i for i in byname.get(short,[]) if [a for a,_ in fields(i)]==nat]
    if len(cand)!=1: bad+=1; continue
    pt={p[0]:p for p in x['props']}
    if not any(p[1].startswith('MessageParser') for p in x['props'][:3]): continue
    seq=[]; pub=[p for p in x['props'][len(nat):] if not p[2] and p[1]!='Il2CppGoogle.Protobuf.Reflection.MessageDescriptor']
    fl=fields(cand[0]); items=[]
    for nm,idx in fl:
        p=pt[nm]
        if p[2] and p[1]=='System.Int32' and idx in dv: items.append([ci(dd+dv[idx]),None])
        elif not p[2] and p[1]!='Il2CppGoogle.Protobuf.UnknownFieldSet' and items and items[-1][1] is None: items[-1][1]=p[1]
    # public properties: one per field, in order (then Has.../Case)
    q=0; res=[]
    ok=True
    for num,ty in items:
        res.append([num,ty])
    x['pub']=pub; out[x['name']]={'fields':res,'pub':[p[1] for p in pub],'token':x['token'],'asm':x['asm']}
print('messages',len(out),'unmatched',bad)
json.dump(out,open('newmsgs.json','w'))
for n in 'hfi hff hfg hfl kox kry kso jxh jze ksh kup'.split(): print(n,out.get('Il2Cpp.'+n))
