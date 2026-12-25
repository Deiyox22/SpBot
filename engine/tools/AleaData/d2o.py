import struct,sys
class D2O:
    def __init__(s,path):
        b=s.b=open(path,'rb').read(); assert b[:3]==b'D2O'; p=struct.unpack('>i',b[3:7])[0]; n=struct.unpack('>i',b[p:p+4])[0]; p+=4
        s.idx={}
        for i in range(n//8):
            k,o=struct.unpack('>ii',b[p:p+8]); s.idx[k]=o; p+=8
        s.p=p; s.cls={}
        for _ in range(s.i()):
            c=s.i(); nm=s.u(); pk=s.u(); f=[]
            for _ in range(s.i()):
                f.append((s.u(),s.t()))
            s.cls[c]=(nm,f)
    def i(s): v=struct.unpack('>i',s.b[s.p:s.p+4])[0]; s.p+=4; return v
    def u(s): n=struct.unpack('>H',s.b[s.p:s.p+2])[0]; s.p+=2; v=s.b[s.p:s.p+n].decode('utf-8','replace'); s.p+=n; return v
    def t(s):
        k=s.i()
        if k==-99: s.u(); return (k,s.t())
        return (k,None)
    def v(s,t):
        k,sub=t
        if k in(-1,-5): return s.i()
        if k==-6: return s.i()&0xffffffff
        if k==-2: s.p+=1; return s.b[s.p-1]!=0
        if k==-3: return s.u()
        if k==-4: v=struct.unpack('>d',s.b[s.p:s.p+8])[0]; s.p+=8; return v
        if k==-99: return [s.v(sub) for _ in range(s.i())]
        c=s.i(); 
        if c==-1431655766: return None
        return s.obj(c)
    def obj(s,c):
        nm,f=s.cls[c]; return {'_':nm,**{n:s.v(t) for n,t in f}}
    def get(s,k): s.p=s.idx[k]; return s.obj(s.i())
    def all(s): return {k:s.get(k) for k in s.idx}
