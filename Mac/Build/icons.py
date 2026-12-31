#!/usr/bin/env python3
# Re-render the original vector resources. PNG and ICNS are checked in, so
# building the application does not require the optional cairosvg dependency.
from pathlib import Path
import struct
import cairosvg
assets=Path(__file__).resolve().parents[1]/'App'/'Assets'
def render(svg,n):
    return cairosvg.svg2png(bytestring=(assets/(svg+'.svg')).read_bytes(),output_width=n,output_height=n)
def item(tag,body):
    return tag.encode()+struct.pack('>I',len(body)+8)+body
(assets/'Mark.png').write_bytes(render('Mark',256))
(assets/'Tray.png').write_bytes(render('Tray',36))
icons={'icp4':16,'icp5':32,'icp6':64,'ic07':128,'ic08':256,'ic09':512,'ic10':1024,'ic11':32,'ic12':64,'ic13':256,'ic14':512}
(assets/'AppIcon.icns').write_bytes(item('icns',b''.join(item(tag,render('Mark',n)) for tag,n in icons.items())))
