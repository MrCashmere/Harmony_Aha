#!/usr/bin/env python3
"""Read-only integrity checks for an extracted, signed, offline .app."""
import hashlib, json, plistlib, struct, sys
from pathlib import Path

app=Path(sys.argv[1]).resolve()
contents=app/'Contents'
binaries=contents/'MacOS'
info=plistlib.loads((contents/'Info.plist').read_bytes())
assert info['LSMinimumSystemVersion']=='15.0'
assert info['CFBundleName']==info['CFBundleDisplayName']==info['CFBundleExecutable']=='Aha'
assert info['CFBundleIdentifier']=='org.commshare.mac.HuappleConnect'
for name in ('LICENSE', 'LICENSING.md'):
    assert (contents/'Resources'/'Notices'/name).read_bytes()==(Path(__file__).resolve().parents[2]/name).read_bytes()
assert b'LicenseRef-MITNC-1.1' in (contents/'Resources/Notices/LICENSE').read_bytes()
assert (contents/'Resources/Guide.txt').read_text().startswith('Aha '+info['CFBundleShortVersionString'])
assert {item.name for item in contents.iterdir()} == {'Info.plist', 'Resources', 'MacOS', '_CodeSignature'}
assert {item.name for item in (contents/'Resources').iterdir()} == {'AppIcon.icns', 'Guide.txt', 'Notices'}
assert {item.name for item in (contents/'Resources/Notices').iterdir()} == {
    'Avalonia.txt','Dotnet-ThirdParty.txt','Dotnet.txt','HarfBuzzSharp.txt','MicroCom.txt',
    'SkiaSharp-ThirdParty.txt','SkiaSharp.txt','BouncyCastle-LICENSE.md','LICENSE','LICENSING.md'}
for k in ('NSBluetoothAlwaysUsageDescription','NSLocalNetworkUsageDescription',
          'NSLocationUsageDescription','NSLocationWhenInUseUsageDescription'): assert info[k]
assert (contents/'Resources'/(info['CFBundleIconFile']+'.icns')).read_bytes().startswith(b'icns')
required={'Aha','libCommShareNative.dylib','libAvaloniaNative.dylib','libSkiaSharp.dylib','libHarfBuzzSharp.dylib'}
assert {p.name for p in binaries.iterdir()}==required
def unpack(fmt,b,off):return struct.unpack_from(fmt,b,off)
def text(b,off):
    length=shift=0
    for _ in range(5):
        first=b[off];off+=1
        length|=(first&127)<<shift
        if first<128:break
        shift+=7
    return b[off:off+length].decode(),off+length
def managed(b):
    # The SDK's SingleFile host marker directly follows the manifest offset.
    magic=bytes.fromhex('8b1202b96a612038727b930214d7a03213f5b9e6efae3318ee3b2dce24b36aae')
    marker=b.index(magic)
    p,=unpack('<q',b,marker-8)
    assert 0<p<len(b)
    major,minor,n=unpack('<III',b,p)
    assert (major,minor)==(6,0) and 20<n<1024
    _,i=text(b,p+12)
    deps,dl,conf,cl,flags=unpack('<qqqqq',b,i); i+=40
    metadata=json.loads(b[deps:deps+dl])
    assert 'Aha/'+info['CFBundleShortVersionString'] in metadata['libraries']
    target=metadata['runtimeTarget']['name']
    opts=json.loads(b[conf:conf+cl])['runtimeOptions']
    assert target.endswith('/osx-arm64') and 'framework' not in opts and 'frameworks' not in opts
    files=set()
    for _ in range(n):
        off,size,compressed,kind=unpack('<qqqB',b,i)
        name,i=text(b,i+25)
        assert 0<off and 0<size and off+(compressed or size)<=len(b) and name not in files
        assert not name.startswith('/') and '..' not in name.split('/')
        if kind==1 and not compressed:assert b[off:off+2]==b'MZ',name
        files.add(name)
    for dll in ('System.Private.CoreLib','Aha','CommShare.Core','Avalonia.Native','Avalonia.Skia',
                'Avalonia.Themes.Fluent','BouncyCastle.Cryptography','System.Net.Security','System.IO.Compression','SkiaSharp','HarfBuzzSharp'):
        assert dll+'.dll' in files,dll
    assert not files.intersection({'CommShare.UiTests.dll','CommShare.Tests.dll','Avalonia.Headless.dll','Avalonia.Win32.dll','Avalonia.X11.dll'})
    print('Managed bundle:',n,'entries,',target,'self-contained, no test binaries')

def signature(b,start,size,primary):
    block=memoryview(b)[start:start+size]
    magic,total,count=unpack('>III',block,0)
    assert magic==0xfade0cc0 and total<=size and 0<count<30
    parts={}
    for index in range(count):
        slot,offset=unpack('>II',block,12+8*index)
        tag,length=unpack('>II',block,offset)
        assert offset+length<=total
        parts[slot]=block[offset:offset+length]
    cd=parts[0]
    magic,_,version,flags,hashoff,ident,extras,pages,limit=unpack('>9I',cd,0)
    hsize,alg,_,exp=unpack('>4B',cd,36)
    assert magic==0xfade0c02 and limit==start and hsize==32 and alg==2
    assert flags&2, "Expected local ad-hoc signing"
    if 65536 in parts: assert len(parts[65536])==8, "Unexpected CMS contents"
    for slot in (2,5,7):
        if slot in parts:
            pos=hashoff-slot*hsize
            assert extras>=slot and cd[pos:pos+hsize]==hashlib.sha256(parts[slot]).digest(),slot
    page=1<<exp
    assert pages==(limit+page-1)//page
    buf=memoryview(b)
    for i in range(pages):
        computed=hashlib.sha256(buf[i*page:min(limit,(i+1)*page)]).digest()
        pos=hashoff+hsize*i
        assert cd[pos:pos+hsize]==computed,('invalid signed page',i)
    if primary:
        label=bytes(cd[ident:]).split(b'\0',1)[0].decode()
        assert label==info['CFBundleIdentifier']
        for slot,path in [(1,'Info.plist'),(3,'_CodeSignature/CodeResources')]:
            assert slot<=extras
            pos=hashoff-slot*hsize
            assert cd[pos:pos+hsize]==hashlib.sha256((contents/path).read_bytes()).digest(),path
        ent=plistlib.loads(bytes(parts[5][8:]))
        assert ent=={'com.apple.security.cs.allow-jit':True}
        assert cd[hashoff-5*hsize:hashoff-4*hsize]==hashlib.sha256(parts[5]).digest()
    return hashlib.sha256(cd).digest()[:20]

def macho(path):
    b=path.read_bytes()
    magic,cpu,_,kind,n,cmdsz,flags,_=unpack('<8I',b,0)
    assert magic==0xfeedfacf and cpu==0x100000c and flags&1
    assert (path.stat().st_mode&0o111) and n<500
    primary=path.name==info['CFBundleExecutable']
    assert kind==(2 if primary else 6)
    deps=[];sig=None;at=32
    for i in range(n):
        cmd,size=unpack('<II',b,at)
        if cmd==0x1d: sig=unpack('<II',b,at+8)
        if cmd in (0xc,0x80000018,0x8000001f):
            nameoffset,=unpack('<I',b,at+8)
            name=b[at+nameoffset:at+size].split(b'\0')[0].decode()
            assert name.startswith(('/usr/lib/','/System/Library/')) or name.split('/')[-1] in required,name
            deps.append(name.split('/')[-1])
        if cmd==0x32:
            platform,minimum=unpack('<II',b,at+8)
            assert platform==1 and minimum<=15<<16
        at+=size
    assert at==32+cmdsz and sig and sum(sig)<=len(b)
    if primary: managed(b)
    if path.name=='libCommShareNative.dylib':
        assert b'CSFixture' not in b and b'cs_fixture_step' not in b, 'Unexpected test bridge'
        assert set(['IOBluetooth','CoreWLAN','CoreLocation','CoreBluetooth','Security','Foundation','ServiceManagement']).issubset(deps)
        for entry in ('bridge_size','permission','login','secret_read','secret_save','secret_delete',
                      'bt_start','bt_paired','bt_stop','bt_write','wifi_info','wifi_join','wifi_leave'):
            assert ('_cs_'+entry+'\0').encode() in b,entry
    cdhash=signature(b,*sig,primary)
    print('arm64',path.name,cdhash.hex(),len(deps),'system imports')
    return cdhash
hashes={f.name:macho(f) for f in sorted(binaries.iterdir())}
resources=plistlib.loads((contents/'_CodeSignature'/'CodeResources').read_bytes())['files2']
for name,digest in hashes.items():
    if name==info['CFBundleExecutable']: continue
    assert resources['MacOS/'+name]['cdhash']==digest,name
for r in (contents/'Resources').rglob('*'):
    if not r.is_file(): continue
    path=str(r.relative_to(contents))
    assert resources[path]['hash2']==hashlib.sha256(r.read_bytes()).digest(),path
print('Signed application and resources verified')
