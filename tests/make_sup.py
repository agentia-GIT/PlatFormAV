import struct,sys
from PIL import Image,ImageDraw,ImageFont
def seg(pts,t,data): return b'PG'+struct.pack('>IIBH',int(pts*90000),0,t,len(data))+data
def rle(img):
    w,h=img.size;px=img.load();out=bytearray()
    for y in range(h):
        x=0
        while x<w:
            c=px[x,y]
            if c!=0: out.append(c);x+=1
            else:
                n=0
                while x<w and px[x,y]==0 and n<63: n+=1;x+=1
                out+=bytes([0,n])
        out+=b'\x00\x00'
    return bytes(out)
def cue(text,start,end,W=1280,H=720):
    f=ImageFont.truetype('/usr/share/fonts/truetype/dejavu/DejaVuSans-Bold.ttf',44)
    im=Image.new('L',(900,70),0);ImageDraw.Draw(im).text((10,8),text,font=f,fill=255)
    bb=im.getbbox();im=im.crop((max(0,bb[0]-6),max(0,bb[1]-6),bb[2]+6,bb[3]+6))
    im=im.point(lambda v:1 if v>128 else 0)
    w,h=im.size;x=(W-w)//2;y=H-120
    pcs=struct.pack('>HHBHBBBB',W,H,0x10,0,0x80,0,0,1)+struct.pack('>HBBHH',0,0,0,x,y)
    wds=struct.pack('>BBHHHH',1,0,x,y,w,h)
    pds=struct.pack('>BB',0,0)+bytes([0,16,128,128,0])+bytes([1,235,128,128,255])
    r=rle(im)
    ods=struct.pack('>HBB',0,0,0xC0)+struct.pack('>I',len(r)+4)[1:]+struct.pack('>HH',w,h)+r
    o=seg(start,0x16,pcs)+seg(start,0x17,wds)+seg(start,0x14,pds)+seg(start,0x15,ods)+seg(start,0x80,b'')
    pcs2=struct.pack('>HHBHBBBB',W,H,0x10,1,0x00,0,0,0)
    o+=seg(end,0x16,pcs2)+seg(end,0x17,struct.pack('>BBHHHH',1,0,x,y,w,h))+seg(end,0x80,b'')
    return o
cues=[("Bonjour tout le monde",1.0,3.0),("Ceci est un test d'OCR",4.0,6.5),("La fin du film",8.0,9.5)]
open(sys.argv[1],'wb').write(b''.join(cue(*c) for c in cues))
