import json,re
from google.protobuf import descriptor_pb2 as D
R=D.FileDescriptorSet(); R.ParseFromString(open('read.desc','rb').read())
m=json.load(open('C:/Users/antho/Desktop/Els Tech/botdofus/SpBot/engine/src/A2B.Auralis/type-urls.json'))['obfuscatedToReadable']
r2o={v.split('/')[1]:k.split('/')[1] for k,v in m.items()}
TY={1:'d',2:'f',3:'l',4:'L',5:'i',8:'b',9:'s',12:'y',13:'u',16:'l',17:'i',18:'l',15:'i',6:'L',7:'u'}
old={}; oldenum={}
def walk(f,pre,x,top):
    full=pre+'.'+x.name
    fs=[]
    maps={full+'.'+n.name:n for n in x.nested_type if n.options.map_entry}
    for q in x.field:
        t=TY.get(q.type)
        tn=q.type_name.lstrip('.')
        if q.type==14: t='E:'+tn
        if q.type==11:
            t='A' if tn=='google.protobuf.Any' else 'M:'+tn
            if tn in maps:
                e=maps[tn].field; t='map(%s,%s)'%tuple((TY.get(z.type) or ('E:' if z.type==14 else 'M:')+z.type_name.lstrip('.')) for z in e)
        one=q.HasField('oneof_index') and not q.proto3_optional
        fs.append([q.number,q.name,('R' if q.label==3 and 'map' not in t else '')+t, one, q.proto3_optional])
    old[full]={'file':f.name,'fields':fs,'top':top,'obf':r2o.get(full)}
    for n in x.nested_type:
        if not n.options.map_entry: walk(f,full,n,False)
    for e in x.enum_type: oldenum[full+'.'+e.name]=[(v.name,v.number) for v in e.value]
for f in R.file:
    if f.package.startswith('google'): continue
    for x in f.message_type: walk(f,f.package,x,True)
    for e in f.enum_type: oldenum[f.package+'.'+e.name]=[(v.name,v.number) for v in e.value]
N=json.load(open('newmsgs.json')); types={x['name']:x for x in json.load(open('types.json'))}
enum={k:[(a,int(b)) for a,b in v['members']] for k,v in types.items() if v['kind']=='enum'}
KT={'System.Int32':'i','System.Int64':'l','System.UInt32':'u','System.UInt64':'L','System.Boolean':'b','System.String':'s','Il2CppSystem.String':'s','System.Single':'f','System.Double':'d','Il2CppGoogle.Protobuf.ByteString':'y','Il2CppGoogle.Protobuf.WellKnownTypes.Any':'A'}
def kind(t):
    if t in KT: return KT[t]
    if t in enum: return 'E:'+t
    if t in N: return 'M:'+t
    g=re.match(r'(RepeatedField|MapField)`\d<(.*)>$',t)
    if g:
        a=[kind(z) for z in g.group(2).split(',')]
        return 'R'+a[0] if g.group(1)[0]=='R' else 'map(%s)'%','.join(a)
    return '?'+t
new={}
for k,v in N.items():
    fs=[]; pub=[kind(z) for z in v['pub']]; 
    F=[[a,b] for a,b in v['fields']]
    if F and F[-1][1]=='Il2CppSystem.Object': F[-1][1]=None
    j=0
    for a,b in F:
        if b is not None:
            t=kind(b)
            if t=='i' or True:
                while j<len(pub) and pub[j]!=t: j+=1
            fs.append([a,None,t,False]); j+=1
        else:
            t=pub[j] if j<len(pub) else '??'
            fs.append([a,None,t,True]); j+=1
    new[k]={'fields':fs,'top':'+' not in k,'token':v['token'],'game':'Game' in v['asm'],'npub':len(pub)}
