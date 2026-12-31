#!/usr/bin/env python3
"""Assemble, sign, inspect and archive an arm64 CommShare bundle."""
import hashlib, os, plistlib, shutil, struct, subprocess, sys, zipfile
from pathlib import Path

build = Path(__file__).resolve().parent
root=build.parent
out=root/'out'
app=out/'CommShare.app'
signed=app/'Contents'
binpath=signed/'MacOS'
res=signed/'Resources'
pub=out/'publish'
arm=0x0100000c

def run(*args):
    subprocess.run([str(x) for x in args],check=True,cwd=root)

def thin(path,dest):
    b=path.read_bytes()
    magic,count=struct.unpack_from('>II',b)
    if magic in (0xcafebabe,0xcafebabf):
        fmt='>IIIII' if magic==0xcafebabe else '>IIQQII'
        for idx in range(count):
            arch,_,offset,length,*_=struct.unpack_from(fmt,b,8+idx*struct.calcsize(fmt))
            if arch==arm:
                b=b[offset:offset+length]
                break
    if struct.unpack_from('<II',b)!=(0xfeedfacf,arm):
        raise ValueError('Missing arm64 slice in '+path.name)
    dest.write_bytes(b)
    dest.chmod(0o755)

if app.exists(): shutil.rmtree(app)
binpath.mkdir(parents=True)
res.mkdir()
shutil.copyfile(build/'Info.plist',signed/'Info.plist')
shutil.copyfile(root/'App/Assets/AppIcon.icns',res/'AppIcon.icns')
shutil.copytree(root/'Notices',res/'Notices')
shutil.copyfile(root.parent/'notices/BouncyCastle-LICENSE.md',res/'Notices/BouncyCastle-LICENSE.md')
shutil.copyfile(root/'GUIDE.txt',res/'Guide.txt')
for path in res.rglob('*'):
    if path.is_file(): path.chmod(0o644)
for f in ('CommShareMac','libAvaloniaNative.dylib','libSkiaSharp.dylib','libHarfBuzzSharp.dylib'):
    thin(pub/f,binpath/f)
run(sys.executable,build/'native.py',binpath/'libCommShareNative.dylib')
for p in [app,*app.rglob('*')]:
    if p.is_dir() or p.parent==binpath: p.chmod(0o755)
    else: p.chmod(0o644)

if sys.platform=='darwin':
    for lib in sorted(binpath.glob('*.dylib')):
        run('codesign','--force','--sign','-','--timestamp=none',lib)
    run('codesign','--force','--sign','-','--timestamp=none','--entitlements',build/'Jit.plist',app)
    run('codesign','--verify','--deep','--strict','--verbose=2',app)
    run(binpath/'CommShareMac','--self-check')
else:
    signer=os.environ.get('RCODESIGN','rcodesign')
    run(signer,'sign','--timestamp-url','none','--entitlements-xml-file',build/'Jit.plist',app)
    # rcodesign 0.29's verify subcommand requires a CMS signature even for
    # ad-hoc code directories. Check page seals, entitlements, nested cdhashes
    # and resources explicitly on both hosts. Darwin also checks with codesign.

run(sys.executable,'-I',build/'verify.py',app)
version=plistlib.loads((signed/'Info.plist').read_bytes())['CFBundleShortVersionString']
archive=out/f'CommShare-Mac-{version}-arm64.zip'
with zipfile.ZipFile(archive,'w',zipfile.ZIP_DEFLATED,compresslevel=7) as zipout:
    zipout.write(res/'Guide.txt','CommShare 使用指南.txt')
    for path in [app,*sorted(app.rglob('*'))]:
        zipout.write(path,path.relative_to(out))
with zipfile.ZipFile(archive) as zipin:
    if zipin.testzip() is not None: raise ValueError('Archive failed validation')
    if zipin.read('CommShare 使用指南.txt')!=(root/'GUIDE.txt').read_bytes(): raise ValueError('Guide differs')
    for path in binpath.iterdir():
        info=zipin.getinfo(str(path.relative_to(out)))
        if not ((info.external_attr>>16)&0o111):raise ValueError('Lost execution mode')
digest=hashlib.sha256(archive.read_bytes()).hexdigest()
archive.with_suffix('.zip.sha256').write_text(f'{digest}  {archive.name}\n')
print(digest,archive)
