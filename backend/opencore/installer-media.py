"""Identify a macOS installer from its on-disk format and extracted booter."""

import json
import pathlib
import plistlib
import struct
import sys


def media_format(image):
    size = image.stat().st_size
    with image.open('rb') as stream:
        header = stream.read(2048)
        if size >= 512:
            stream.seek(-512, 2)
            if stream.read(4) == b'koly':
                raise SystemExit(
                    'This installer is an Apple UDIF disk image. Convert it to a raw '
                    'DVD/CD master (UDTO) with hdiutil, then select the resulting .cdr '
                    'renamed to .iso. Renaming the original image does not convert it.'
                )
        stream.seek(16 * 2048)
        iso_descriptor = stream.read(7)

        if header[:2] == b'ER':
            block_size = int.from_bytes(header[2:4], 'big')
            if block_size not in (512, 1024, 2048, 4096):
                block_size = 512
            stream.seek(block_size)
            if stream.read(2) == b'PM':
                return 'disk', 'APM/HFS+'

        if iso_descriptor[1:6] == b'CD001':
            return 'cdrom', 'ISO9660'

        # QEMU exposes this raw SATA disk with 512-byte logical sectors.
        protective_mbr = header[510:512] == b'\x55\xaa' and any(
            header[entry + 4] == 0xEE for entry in range(446, 510, 16)
        )
        if protective_mbr and header[512:520] == b'EFI PART':
            header_size = int.from_bytes(header[524:528], 'little')
            current_lba = int.from_bytes(header[536:544], 'little')
            if 92 <= header_size <= 512 and current_lba == 1:
                return 'disk', 'GPT'

        if header[1024:1028] in (b'H+\x00\x04', b'HX\x00\x05'):
            return 'disk', 'HFS+'

    raise SystemExit(
        'Unsupported installer image format. Choose a bootable Intel macOS image '
        'with an ISO9660, APM, GPT, or raw HFS+ layout.'
    )


def pe_machine(image):
    if len(image) >= 64 and image[:2] == b'MZ':
        offset = struct.unpack_from('<I', image, 0x3c)[0]
        if offset + 6 <= len(image) and image[offset:offset + 4] == b'PE\0\0':
            return struct.unpack_from('<H', image, offset + 4)[0]
    return None


def verify_booter(image):
    magic = image[:4]
    # Apple EFI fat binaries use a little-endian architecture table.
    if magic == struct.pack('<I', 0x0EF1FAB9):
        if len(image) < 8:
            raise SystemExit('Apple EFI boot.efi has a truncated fat header.')
        count = struct.unpack_from('<I', image, 4)[0]
        table_end = 8 + count * 20
        if not count or table_end > len(image):
            raise SystemExit('Apple EFI boot.efi has an invalid architecture table.')
        for entry in range(8, table_end, 20):
            cpu, _, offset, size, _ = struct.unpack_from('<5I', image, entry)
            if cpu == 0x01000007 and offset >= table_end and offset + size <= len(image):
                if pe_machine(memoryview(image)[offset:offset + size]) == 0x8664:
                    return
        raise SystemExit('Apple EFI boot.efi has no valid x86_64 PE slice.')

    machine = pe_machine(image)
    if machine is None:
        signature = image[:8].hex(' ') or 'empty file'
        raise SystemExit(f'Unrecognized boot.efi format ({signature}). Use Intel macOS installer or recovery media.')
    if machine != 0x8664:
        raise SystemExit('Installer boot.efi is not x86_64.')


def main():
    image, folder = map(pathlib.Path, sys.argv[1:3])
    kind, container = media_format(image)
    version = plistlib.loads((folder / 'SystemVersion.plist').read_bytes())
    booter = (folder / 'boot.efi').read_bytes()
    # Some Apple recovery images expose an empty booter to 7-Zip but boot
    # through OpenCore. Record that offline architecture verification was unavailable.
    if booter:
        verify_booter(booter)
    print(json.dumps({
        'schema': 1, 'path': str(image), 'bytes': image.stat().st_size,
        'container': container, 'media_kind': kind, 'boot_architecture': 'x86_64' if booter else 'unknown',
        'product_version': version['ProductVersion'], 'product_build': version['ProductBuildVersion'],
    }))


if __name__ == '__main__':
    main()
