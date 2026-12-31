#!/usr/bin/env python3
"""Build the arm64 public-API bridge. Use Apple's SDK on Darwin or Zig's
Darwin libc and symbol-only import lists for an offline Linux cross-build."""
from pathlib import Path
import os, sys, subprocess, tempfile

root = Path(__file__).resolve().parents[1]
dest = Path(sys.argv[1]).resolve() if len(sys.argv) > 1 else root/'out'/'libCommShareNative.dylib'
dest.parent.mkdir(parents=True, exist_ok=True)
frameworks = {
    'CoreFoundation': ['___CFConstantStringClassReference'],
    'Foundation': ['_OBJC_CLASS_$_'+name for name in ('NSArray','NSData','NSDictionary','NSMutableData','NSMutableSet','NSNumber','NSString')],
    'Security': ['_'+name for name in (
        'SecItemAdd','SecItemCopyMatching','SecItemDelete','SecItemUpdate','kSecAttrAccount',
        'kSecAttrLabel','kSecAttrService','kSecClass','kSecClassGenericPassword','kSecReturnData','kSecValueData')],
    'ServiceManagement': ['_OBJC_CLASS_$_SMAppService'],
    'CoreLocation': ['_OBJC_CLASS_$_CLLocationManager'],
    'CoreBluetooth': ['_OBJC_CLASS_$_CBCentralManager','_OBJC_CLASS_$_CBManager'],
    'CoreWLAN': ['_OBJC_CLASS_$_CWWiFiClient'],
    'IOBluetooth': ['_OBJC_CLASS_$_IOBluetooth'+name for name in ('Device','DeviceInquiry','HostController','SDPUUID')],
}
objc = ('_OBJC_CLASS_$_NSObject _OBJC_METACLASS_$_NSObject _OBJC_EHTYPE_id ___objc_personality_v0 '
        '__objc_empty_cache _objc_alloc _objc_autoreleasePoolPop _objc_autoreleasePoolPush _objc_begin_catch '
        '_objc_end_catch _objc_exception_rethrow _objc_msgSend _objc_release _objc_retain _objc_terminate '
        '_objc_autoreleaseReturnValue _objc_retainAutoreleasedReturnValue _objc_storeStrong _objc_retainBlock _objc_alloc_init').split()

def imports(directory, lib, path, symbols):
    # No executable stubs or runtime fallback. ld must resolve every import.
    (directory/f'lib{lib}.tbd').write_text(
        '--- !tapi-tbd\n'
        'tbd-version: 4\ntargets: [ arm64-macos ]\n'
        f"install-name: '{path}'\n"
        'exports:\n  - targets: [ arm64-macos ]\n'
        '    symbols: [ '+', '.join("'"+symbol+"'" for symbol in symbols)+' ]\n...\n')

with tempfile.TemporaryDirectory(prefix='cs-link-') as tmp:
    opts = ['-fobjc-arc','-fobjc-exceptions','-fblocks','-fvisibility=hidden','-D__STDC_WANT_LIB_EXT1__=1',
            '-O2','-g0','-Wall','-Werror','-Wno-deprecated-declarations','-dynamiclib',
            '-Wl,-install_name,@loader_path/libCommShareNative.dylib','-Wl,-dead_strip']
    if sys.platform == 'darwin':
        command = ['xcrun','clang','-arch','arm64','-mmacosx-version-min=15.0']
        for name in frameworks: opts.extend(['-framework',name])
    else:
        command = [os.environ.get('ZIG','zig'),'cc','-target','aarch64-macos.15.0','-DCS_CROSS']
        imports(Path(tmp),'objc','/usr/lib/libobjc.A.dylib',objc)
        opts.extend(['-L'+tmp,'-lobjc'])
        for name, symbols in frameworks.items():
            version = 'C' if name=='Foundation' else 'A'
            path = f'/System/Library/Frameworks/{name}.framework/Versions/{version}/{name}'
            imports(Path(tmp),name,path,symbols)
            opts.append('-l'+name)
    sources = [str(p) for p in sorted((root/'Native').glob('*.m'))]
    subprocess.run([*command,*sources,*opts,'-o',str(dest)],check=True)
    print(dest)
