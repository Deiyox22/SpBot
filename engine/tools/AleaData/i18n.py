import struct
class I:
    def __init__(s,p):
        b=s.b=open(p,'rb').read(); q=struct.unpack('>i',b[:4])[0]; n=struct.unpack('>i',b[q:q+4])[0]; q+=4; e=q+n; s.x={}
        while q<e:
            k=struct.unpack('>i',b[q:q+4])[0]; d=b[q+4]; o=struct.unpack('>i',b[q+5:q+9])[0]; q+=9
            if d: q+=4
            s.x[k]=o
    def __call__(s,k):
        o=s.x.get(k)
        if o is None: return '?'
        n=struct.unpack('>H',s.b[o:o+2])[0]; return s.b[o+2:o+2+n].decode('utf-8','replace')
