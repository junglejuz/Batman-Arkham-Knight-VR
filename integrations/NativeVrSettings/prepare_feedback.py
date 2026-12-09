"""Patch the verified VR settings movie using FFDec and the local MethodIndex tool."""

from pathlib import Path
import re
import sys


def method(source, name):
    match = re.search(r'^\s*trait method QName\([^\n]+,"' + name + r'"\)\s*$', source, re.M)
    start = match.start()
    end = source.index("end ; method", start) + len("end ; method")
    return "\n".join(line.strip() for line in source[start:end].strip().splitlines())


def stock_focus(method_code):
    # 16 is Invert Look in the shipped PauseOptionsGame.XI_SetupMenu.
    # Replace the UID only in calls to the native focus handlers.
    pattern = (r'(^pushstring "XI_On(?:Lost)?Focus"\n)'
               r'getlocal0\n(?:[^\n]+\n){4}callproperty Multiname\("GetUID",[^\n]+\), 0\n'
               r'(?=callpropvoid QName\(PackageNamespace\(""\),"call"\), 2$)')
    result, count = re.subn(pattern, r'\1pushbyte 16\n', method_code, flags=re.M)
    if count != 2:
        raise ValueError(f"Expected two focus callbacks, found {count}")
    return result


def slider_label(method_code):
    # Slider UIDs 32002–32004 map to the three readout callbacks at 32020–32022.
    instructions = '''
getlex QName(PackageInternalNs("rs.ui"),"_UID")
pushshort 32013
ifne multiplier_label
getlex QName(PackageNamespace(""),"name")
pushstring "   "
add
getlocal0
getproperty QName(PackageInternalNs("rs.ui"),"_Value")
add
pushstring "%"
add
returnvalue
multiplier_label:
getlex QName(PackageInternalNs("rs.ui"),"_UID")
pushshort 32002
subtract
setlocal1
getlocal1
pushbyte 0
iflt stock_label
getlocal1
pushbyte 2
ifgt stock_label
getlex QName(PackageNamespace("flash.external"),"ExternalInterface")
pushstring "XI_Get"
getlocal1
pushshort 32020
add_i
pushstring "AKVR"
callproperty QName(PackageNamespace(""),"call"), 3
convert_i
setlocal1
getlocal1
pushbyte 0
iflt stock_label
getlex QName(PackageNamespace(""),"name")
pushstring "   "
add
getlocal1
pushbyte 100
divide
pushbyte 2
callproperty QName(Namespace("http://adobe.com/AS3/2006/builtin"),"toFixed"), 1
add
pushstring "x"
add
returnvalue
stock_label:
'''
    return (method_code.replace('maxstack 2', 'maxstack 5')
            .replace('localcount 1', 'localcount 2')
            .replace('pushscope\n', 'pushscope\n' + instructions, 1))


def refresh_slider_label(method_code):
    # The focused and unfocused animation frames wrap the label in another
    # clip. Resolve the visible text field after XI_Set accepts the new value.
    instructions = '''
getlocal0
getproperty QName(PackageInternalNs("rs.ui"),"_Contents")
getproperty QName(PackageNamespace(""),"Label")
setlocal1
getlocal1
iffalse label_done
getlocal1
getproperty QName(PackageNamespace(""),"Label")
iffalse text_field
getlocal1
getproperty QName(PackageNamespace(""),"Label")
setlocal1
text_field:
getlocal1
getproperty QName(PackageNamespace(""),"Text")
setlocal1
getlocal1
iffalse label_done
getlocal1
getlocal0
callproperty QName(PackageNamespace(""),"GetLabel"), 0
setproperty QName(PackageNamespace(""),"text")
label_done:
'''
    # Support rebuilding from either the stock method or a prior label patch.
    callback = 'callpropvoid QName(PackageNamespace(""),"call"), 4\n'
    before, after = method_code.split(callback, 1)
    tail = after[after.index('returnvoid\n'):]
    return before.replace('localcount 1', 'localcount 2') + callback + instructions + tail


def main():
    pcode, output = map(Path, sys.argv[1:])
    output.mkdir(parents=True, exist_ok=True)
    menu = (pcode / "Menu.pcode").read_text(encoding="utf-8")
    slider = (pcode / "Slider.pcode").read_text(encoding="utf-8")
    for name, code in (
        ('DoPress', stock_focus(method(menu, 'DoPress'))),
        ('OnEnterFrame', stock_focus(method(menu, 'OnEnterFrame'))),
        ('GetLabel', slider_label(method(slider, 'GetLabel'))),
        ('SetVariable', refresh_slider_label(method(slider, 'SetVariable'))),
    ):
        (output / (name + '.pcode')).write_text(code + '\n', encoding="utf-8")


if __name__ == '__main__':
    main()
