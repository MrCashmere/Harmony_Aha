#!/usr/bin/env python3
"""Assemble, sign, inspect and archive an arm64 Aha bundle."""
import hashlib, os, plistlib, shutil, struct, subprocess, sys, zipfile
from pathlib import Path

build = Path(__file__).resolve().parent
root=build.parent
out=root/'out'
app=out/'Aha.app'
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
# Package only the declared notices. Nothing else from a working tree
# or the surrounding output directory belongs in the application.
(res/'Notices').mkdir()
for name in ('Avalonia.txt','Dotnet-ThirdParty.txt','Dotnet.txt','HarfBuzzSharp.txt',
             'MicroCom.txt','SkiaSharp-ThirdParty.txt','SkiaSharp.txt'):
    shutil.copyfile(root/'Notices'/name,res/'Notices'/name)
for name in ('LICENSE', 'LICENSING.md'):
    shutil.copyfile(root.parent/name,res/'Notices'/name)
shutil.copyfile(root.parent/'notices/BouncyCastle-LICENSE.md',res/'Notices/BouncyCastle-LICENSE.md')
shutil.copyfile(root/'GUIDE.txt',res/'Guide.txt')
for f in ('Aha','libAvaloniaNative.dylib','libSkiaSharp.dylib','libHarfBuzzSharp.dylib'):
    thin(pub/f,binpath/f)
run(sys.executable,build/'native.py',binpath/'libCommShareNative.dylib')

def set_bundle_modes():
    for path in [app,*app.rglob('*')]:
        if path.is_symlink():
            raise ValueError('Unexpected symbolic link in application')
        path.chmod(0o755 if path.is_dir() or path.parent==binpath else 0o644)

set_bundle_modes()

if sys.platform=='darwin':
    for lib in sorted(binpath.glob('*.dylib')):
        run('codesign','--force','--sign','-','--timestamp=none',lib)
    run('codesign','--force','--sign','-','--timestamp=none','--entitlements',build/'Jit.plist',app)
else:
    signer=os.environ.get('RCODESIGN','rcodesign')
    run(signer,'sign','--timestamp-url','none','--entitlements-xml-file',build/'Jit.plist',app)
    # rcodesign 0.29's verify subcommand requires a CMS signature even for
    # ad-hoc code directories. Check page seals, entitlements, nested cdhashes
    # and resources explicitly on both hosts. Darwin also checks with codesign.

# The signer creates _CodeSignature/CodeResources after the first pass.
# A private build umask must not make a shared installation unreadable.
set_bundle_modes()
if sys.platform=='darwin':
    run('codesign','--verify','--deep','--strict','--verbose=2',app)
    run(binpath/'Aha','--self-check')
run(sys.executable,'-I',build/'verify.py',app)
version=plistlib.loads((signed/'Info.plist').read_bytes())['CFBundleShortVersionString']
archive=out/f'Aha-Mac-{version}-arm64.zip'
with zipfile.ZipFile(archive,'w',zipfile.ZIP_DEFLATED,compresslevel=7) as zipout:
    zipout.write(res/'Guide.txt','Aha 使用指南.txt')
    for path in [app,*sorted(app.rglob('*'))]:
        zipout.write(path,path.relative_to(out))
with zipfile.ZipFile(archive) as zipin:
    if zipin.testzip() is not None: raise ValueError('Archive failed validation')
    if zipin.read('Aha 使用指南.txt')!=(root/'GUIDE.txt').read_bytes(): raise ValueError('Guide differs')
    for info in zipin.infolist():
        executable=info.is_dir() or Path(info.filename).parent==binpath.relative_to(out)
        expected=0o755 if executable else 0o644
        if ((info.external_attr>>16)&0o7777)!=expected:
            raise ValueError('Unexpected permissions for '+info.filename)
digest=hashlib.sha256(archive.read_bytes()).hexdigest()
archive.with_suffix('.zip.sha256').write_text(f'{digest}  {archive.name}\n')
print(digest,archive)
