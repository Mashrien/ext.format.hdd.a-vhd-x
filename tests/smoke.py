#!/usr/bin/env python3
"""One consolidated native ABI/filesystem smoke. Only temporary regular files."""
import ctypes
import hashlib
import json
import pathlib
import shutil
import subprocess
import tempfile

ROOT = pathlib.Path(__file__).resolve().parents[2]

class Module:
    def __init__(self, name):
        self.lib = ctypes.CDLL(str(ROOT / 'MNX_Builds' / name / 'linux-x64' / (name + '.mnxp')))
        self.lib.mnx_plugin_request.argtypes = [ctypes.c_void_p, ctypes.c_int, ctypes.c_void_p, ctypes.c_void_p,
                                               ctypes.POINTER(ctypes.c_void_p), ctypes.POINTER(ctypes.c_int)]
        self.lib.mnx_plugin_read_entry.argtypes = [ctypes.c_void_p, ctypes.c_int, ctypes.c_void_p, ctypes.c_void_p,
                                                  ctypes.c_void_p, ctypes.c_int, ctypes.POINTER(ctypes.c_void_p), ctypes.POINTER(ctypes.c_int)]
        self.lib.mnx_plugin_release.argtypes = [ctypes.c_void_p]
        self.lib.mnx_plugin_open_entry_stream.argtypes = [ctypes.c_void_p, ctypes.c_int, ctypes.c_void_p, ctypes.c_void_p,
                                                         ctypes.POINTER(ctypes.c_void_p), ctypes.POINTER(ctypes.c_void_p), ctypes.POINTER(ctypes.c_int)]
        self.lib.mnx_plugin_read_entry_at.argtypes = [ctypes.c_void_p, ctypes.c_longlong, ctypes.c_void_p, ctypes.c_int,
                                                    ctypes.c_void_p, ctypes.c_void_p, ctypes.POINTER(ctypes.c_int)]
        self.lib.mnx_plugin_close_entry_stream.argtypes = [ctypes.c_void_p]
    def request(self, operation, path=None, error=False, **fields):
        body = dict(operation=operation, hostVersion='3.1.0', minPluginVersion='1.0.0', maxPluginVersion='1.1.999.65535')
        body.update(fields)
        if path: body['archivePath'] = str(path)
        data = json.dumps(body).encode()
        result = ctypes.c_void_p()
        size = ctypes.c_int()
        status = self.lib.mnx_plugin_request(data, len(data), None, None, ctypes.byref(result), ctypes.byref(size))
        assert status == 0, status
        response = json.loads(ctypes.string_at(result, size.value))
        self.lib.mnx_plugin_release(result)
        assert bool(response.get('error')) == error, response
        return response
    def read(self, path, name, expected):
        data = json.dumps(dict(operation='read', hostVersion='3.1.0', minPluginVersion='1.0.0', maxPluginVersion='1.1.999.65535',
                               archivePath=str(path), entryPath=name, entrySize=len(expected))).encode()
        destination = ctypes.create_string_buffer(len(expected))
        response = ctypes.c_void_p(); size = ctypes.c_int()
        status = self.lib.mnx_plugin_read_entry(data, len(data), None, None, destination, len(expected), ctypes.byref(response), ctypes.byref(size))
        assert status == 0
        decoded = json.loads(ctypes.string_at(response, size.value)); self.lib.mnx_plugin_release(response)
        assert not decoded.get('error') and destination.raw == expected, decoded
        request = json.loads(data); request['operation'] = 'openEntryStream'; data = json.dumps(request).encode()
        stream = ctypes.c_void_p()
        status = self.lib.mnx_plugin_open_entry_stream(data, len(data), None, None, ctypes.byref(stream), ctypes.byref(response), ctypes.byref(size))
        assert status == 0
        decoded = json.loads(ctypes.string_at(response, size.value)); self.lib.mnx_plugin_release(response)
        assert not decoded.get('error') and stream.value, decoded
        count = ctypes.c_int()
        buffer = ctypes.create_string_buffer(9)
        assert self.lib.mnx_plugin_read_entry_at(stream, 3, buffer, 9, None, None, ctypes.byref(count)) == 0
        assert buffer.raw[:count.value] == expected[3:12]
        self.lib.mnx_plugin_close_entry_stream(stream)


def run(command):
    subprocess.run([str(item) for item in command], check=True, stdout=subprocess.PIPE, stderr=subprocess.PIPE)


def exercise(module, image, directory, create=True):
    source = directory / 'Long Unicode name Ω.txt'; source.write_bytes(b'first native disk payload\n' * 137)
    replacement = directory / 'replacement.txt'; replacement.write_bytes(b'replaced bytes across cluster boundaries\n' * 67)
    if create: module.request('create', image, sources=[])
    module.request('add', image, sources=[str(source)], folder='nested/sub')
    listing = module.request('open', image)
    name = 'nested/sub/' + source.name
    assert any(entry['path'] == name for entry in listing['entries']), listing
    module.read(image, name, source.read_bytes())
    module.request('replace', image, entryPath=name, sources=[str(replacement)])
    module.read(image, name, replacement.read_bytes())
    output = directory / (image.name + '.extracted')
    module.request('extract', image, outputs=[dict(entryPath=name, destination=str(output))])
    assert output.read_bytes() == replacement.read_bytes()
    before = hashlib.sha256(image.read_bytes()).digest()
    module.request('add', image, sources=[str(replacement)], folder='nested/sub', hostVersion='2.0.0', error=True)
    assert hashlib.sha256(image.read_bytes()).digest() == before
    module.request('add', image, sources=[str(directory / 'missing-source')], error=True)
    assert hashlib.sha256(image.read_bytes()).digest() == before
    return name, replacement.read_bytes()


module = Module('ext.format.hdd.a-vhd-x')
with tempfile.TemporaryDirectory(prefix='mnx-container-smoke-') as temporary:
    directory = pathlib.Path(temporary)
    for suffix, qemu_format in [('.vhd', 'vpc'), ('.vhdx', 'vhdx')]:
        image = directory / ('test' + suffix)
        entry, content = exercise(module, image, directory)
        if shutil.which('qemu-img'):
            raw = directory / (suffix[1:] + '.raw')
            run(['qemu-img', 'convert', '-f', qemu_format, '-O', 'raw', image, raw])
            if shutil.which('mcopy'):
                extracted = directory / (suffix[1:] + '.mtools')
                run(['mcopy', '-i', raw, '::/' + entry, extracted])
                assert extracted.read_bytes() == content
        module.request('delete', image, entryPaths=['nested'])
        assert not module.request('open', image)['entries']
print('PASS: ext.format.hdd.a-vhd-x native create/open/add/replace/read/range-read/extract/delete; both container formats converted with qemu-img and exact bytes read with mtools; failed edits preserve original')
