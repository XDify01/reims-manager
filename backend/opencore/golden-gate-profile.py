"""Apply or revert the experimental macOS 27 Golden Gate Route A OpenCore relaxation profile."""
import copy
import json
import pathlib
import plistlib
import sys

APPLE = '7C436110-AB2A-4BBB-A880-FE41995C9F82'
RELAX_CSR = bytes([0x03, 0x08, 0x00, 0x00])
BRIDGE_KEXT = 'ReimsMetalCompat.kext'
BRIDGE_ARGS = frozenset(('-reimsmetal', '-reimsmetaloff'))
GOLDEN_GATE_ARGS = (
    '-v',
    'keepsyms=1',
    'serial=3',
    'debug=0x108',
    '-lilubetaall',
    '-crypt_force_avx',
    'amfi_get_out_of_my_way=1',
    'ipc_control_port_options=0',
    'auxKCAtBoot=false',
)
RELAXATION_ONLY_ARGS = frozenset((
    '-lilubetaall',
    '-crypt_force_avx',
    'amfi_get_out_of_my_way=1',
    'amfi_force_policy=8',
    'ipc_control_port_options=0',
    'auxKCAtBoot=false',
))

# Canonical load order for macOS 27 Golden Gate Route A kexts when staged in EFI/OC/Kexts.
GOLDEN_GATE_KEXTS = (
    ('Lilu.kext', 'Contents/MacOS/Lilu', '25.0.0', '27.99.99', 'Lilu Golden Gate patcher'),
    ('RestrictEvents.kext', 'Contents/MacOS/RestrictEvents', '25.0.0', '27.99.99', 'RestrictEvents Golden Gate support'),
    ('CryptexFixup.kext', 'Contents/MacOS/CryptexFixup', '27.0.0', '27.99.99', 'CryptexFixup Golden Gate support'),
    ('IntelCommpage.kext', 'Contents/MacOS/IntelCommpage', '27.0.0', '27.99.99', 'IntelCommpage Golden Gate support'),
    ('HaoExec.kext', 'Contents/MacOS/HaoExec', '27.0.0', '27.99.99', 'HaoExec Golden Gate support'),
    ('Graft.kext', 'Contents/MacOS/Graft', '20.0.0', '', 'Binds and routes the owned guest kexts'),
    ('ReimsGraphics.kext', 'Contents/MacOS/ReimsGraphics', '20.0.0', '', 'The reims-graphics display, accelerator and device control'),
    ('RgfxGate.kext', 'Contents/MacOS/RgfxGate', '20.0.0', '', 'Installs the reims-graphics Metal bundle and admits it'),
)
GOLDEN_GATE_ONLY_KEXTS = frozenset((
    'CryptexFixup.kext',
    'IntelCommpage.kext',
    'HaoExec.kext',
    'Graft.kext',
    'ReimsGraphics.kext',
    'RgfxGate.kext',
))


def _kext_entry(bundle_path: str, executable_path: str, min_kernel: str, max_kernel: str, comment: str) -> dict:
    return {
        'Arch': 'x86_64',
        'BundlePath': bundle_path,
        'Comment': comment,
        'Enabled': True,
        'ExecutablePath': executable_path,
        'MaxKernel': max_kernel,
        'MinKernel': min_kernel,
        'PlistPath': 'Contents/Info.plist',
    }


def _reconcile_golden_gate_kexts(kernel: dict, kexts_dir: pathlib.Path | None) -> None:
    existing = [entry for entry in kernel.get('Add', []) if isinstance(entry, dict)]
    by_bundle: dict[str, dict] = {}
    others: list[dict] = []
    specs = {bundle: spec for spec in GOLDEN_GATE_KEXTS for bundle in (spec[0],)}

    for entry in existing:
        bundle = entry.get('BundlePath', '')
        if bundle == BRIDGE_KEXT:
            entry['Enabled'] = False
            others.append(entry)
        elif bundle in specs:
            by_bundle[bundle] = entry
        else:
            others.append(entry)

    has_staged_dir = kexts_dir is not None and kexts_dir.is_dir()
    ordered_gg: list[dict] = []
    for bundle, exe, min_k, max_k, comment in GOLDEN_GATE_KEXTS:
        entry = by_bundle.get(bundle)
        staged = has_staged_dir and (kexts_dir / bundle).is_dir()
        if entry is None and staged:
            entry = _kext_entry(bundle, exe, min_k, max_k, comment)
        if entry is not None:
            entry['Enabled'] = True
            if bundle in ('Lilu.kext', 'RestrictEvents.kext') and entry.get('MaxKernel', '') == '25.99.99':
                entry['MaxKernel'] = '27.99.99'
            ordered_gg.append(entry)

    if ordered_gg:
        kernel['Add'] = ordered_gg + others
    elif existing:
        kernel['Add'] = others


def _reconcile_golden_gate_drivers(uefi: dict, drivers_dir: pathlib.Path | None) -> None:
    if drivers_dir is None or not (drivers_dir / 'apfs.efi').is_file():
        return
    drivers = [entry for entry in uefi.get('Drivers', []) if isinstance(entry, dict)]
    apfs_entry = next((entry for entry in drivers if entry.get('Path') == 'apfs.efi'), None)
    if apfs_entry is None:
        drivers.append({
            'Arguments': '',
            'Comment': 'APFS driver (Golden Gate / local donor)',
            'Enabled': True,
            'LoadEarly': False,
            'Path': 'apfs.efi',
        })
    else:
        apfs_entry['Enabled'] = True
    uefi['Drivers'] = drivers


GOLDEN_GATE_BUILTIN_PATCHES = (
    {
        'Arch': 'x86_64',
        'Base': '',
        'Comment': 'Fix getattrlist ENOTTY for HFS+ disk images on QEMU (Darwin 27)',
        'Count': 1,
        'Enabled': True,
        'Find': '48c785b0fcffff000000006641837e72107555488d95b0fcffffbe21412040',
        'Identifier': 'kernel',
        'Limit': 0,
        'Mask': '',
        'MinKernel': '27.0.0',
        'MaxKernel': '27.99.99',
        'Replace': '48c785b0fcffff000000006641837e7210eb55488d95b0fcffffbe21412040',
        'ReplaceMask': '',
        'Skip': 0,
    },
)


def _reconcile_golden_gate_patches(kernel: dict, kernel_patches: list[dict] | None) -> None:
    provided = [entry for entry in (kernel_patches or ()) if isinstance(entry, dict)]
    provided_comments = {entry.get('Comment', '') for entry in provided if entry.get('Comment')}
    combined = [
        *provided,
        *(patch for patch in GOLDEN_GATE_BUILTIN_PATCHES if patch['Comment'] not in provided_comments),
    ]
    if not combined:
        return
    existing = [entry for entry in kernel.get('Patch', []) if isinstance(entry, dict)]
    by_comment = {entry.get('Comment', ''): i for i, entry in enumerate(existing) if entry.get('Comment')}
    for raw in combined:
        if not isinstance(raw, dict):
            continue
        decoded = {
            'Arch': str(raw.get('Arch', 'x86_64')),
            'Base': str(raw.get('Base', '')),
            'Comment': str(raw.get('Comment', '')),
            'Count': int(raw.get('Count', 1)),
            'Enabled': bool(raw.get('Enabled', True)),
            'Find': bytes.fromhex(raw['Find']) if isinstance(raw.get('Find'), str) else bytes(raw.get('Find', b'')),
            'Identifier': str(raw.get('Identifier', 'kernel')),
            'Limit': int(raw.get('Limit', 0)),
            'Mask': bytes.fromhex(raw['Mask']) if isinstance(raw.get('Mask'), str) else bytes(raw.get('Mask', b'')),
            'MaxKernel': str(raw.get('MaxKernel', '27.2.0')),
            'MinKernel': str(raw.get('MinKernel', '27.2.0')),
            'Replace': bytes.fromhex(raw['Replace']) if isinstance(raw.get('Replace'), str) else bytes(raw.get('Replace', b'')),
            'ReplaceMask': bytes.fromhex(raw['ReplaceMask']) if isinstance(raw.get('ReplaceMask'), str) else bytes(raw.get('ReplaceMask', b'')),
            'Skip': int(raw.get('Skip', 0)),
        }
        comment = decoded['Comment']
        if comment in by_comment:
            existing[by_comment[comment]] = decoded
        else:
            by_comment[comment] = len(existing)
            existing.append(decoded)
    kernel['Patch'] = existing


def patch_config(
    config: dict,
    enable: bool,
    kexts_dir: pathlib.Path | None = None,
    kernel_patches: list[dict] | None = None,
    drivers_dir: pathlib.Path | None = None,
) -> dict:
    """Return a copy of config with the Golden Gate PoC profile enabled or reverted."""
    result = copy.deepcopy(config)
    security = result.setdefault('Misc', {}).setdefault('Security', {})
    kernel = result.setdefault('Kernel', {})
    quirks = kernel.setdefault('Quirks', {})
    uefi = result.setdefault('UEFI', {})
    nvram = result.setdefault('NVRAM', {})
    add_apple = nvram.setdefault('Add', {}).setdefault(APPLE, {})
    delete_apple = nvram.setdefault('Delete', {}).setdefault(APPLE, [])

    raw_args = add_apple.get('boot-args', '')
    if not isinstance(raw_args, str):
        raw_args = ''
    tokens = [tok for tok in raw_args.split() if tok not in BRIDGE_ARGS]

    if enable:
        security['ScanPolicy'] = 0x301
        security['SecureBootModel'] = 'Disabled'
        security['DmgLoading'] = 'Any'
        quirks['DisableLinkeditJettison'] = True
        add_apple['csr-active-config'] = RELAX_CSR
        cleaned_tokens = [tok for tok in tokens if not tok.startswith('amfi_force_policy=')]
        add_apple['boot-args'] = ' '.join(dict.fromkeys([*cleaned_tokens, *GOLDEN_GATE_ARGS]))
        _reconcile_golden_gate_kexts(kernel, kexts_dir)
        _reconcile_golden_gate_drivers(uefi, drivers_dir or (kexts_dir.parent / 'Drivers' if kexts_dir else None))
        _reconcile_golden_gate_patches(kernel, kernel_patches)
    else:
        security['ScanPolicy'] = 0x301
        security['SecureBootModel'] = 'Disabled'
        security['DmgLoading'] = 'Signed'
        add_apple['csr-active-config'] = bytes(4)
        cleaned = [tok for tok in tokens if tok not in RELAXATION_ONLY_ARGS and not tok.startswith('amfi_force_policy=')]
        add_apple['boot-args'] = ' '.join(cleaned) if cleaned else '-v keepsyms=1 serial=3 debug=0x108'
        for entry in kernel.get('Add', []):
            if isinstance(entry, dict) and entry.get('BundlePath') in GOLDEN_GATE_ONLY_KEXTS:
                entry['Enabled'] = False
        for entry in kernel.get('Patch', []):
            if isinstance(entry, dict) and str(entry.get('MinKernel', '')).startswith('27.'):
                entry['Enabled'] = False

    for key in ('boot-args', 'csr-active-config'):
        if key not in delete_apple:
            delete_apple.append(key)

    return result


def main(argv: list[str]) -> None:
    if len(argv) < 4:
        raise SystemExit(
            'Usage: golden-gate-profile.py <source.plist> <destination.plist> <Enable|Disable> '
            '[--kexts-dir <Kexts>] [--drivers-dir <Drivers>] [--kernel-patches <patches.json>]'
        )
    source, destination, mode = argv[1:4]
    kexts_dir = pathlib.Path(source).parent / 'Kexts'
    drivers_dir = pathlib.Path(source).parent / 'Drivers'
    kernel_patches: list[dict] | None = None
    idx = 4
    while idx < len(argv):
        flag = argv[idx]
        if idx + 1 >= len(argv):
            raise SystemExit(f'Missing value for {flag}')
        val = argv[idx + 1]
        if flag == '--kexts-dir':
            kexts_dir = pathlib.Path(val)
        elif flag == '--drivers-dir':
            drivers_dir = pathlib.Path(val)
        elif flag == '--kernel-patches':
            raw = json.loads(pathlib.Path(val).read_text(encoding='utf-8'))
            kernel_patches = raw['patches'] if isinstance(raw, dict) and 'patches' in raw else raw
        else:
            raise SystemExit(f'Unknown option: {flag}')
        idx += 2
    normalized = mode.strip().lower()
    if normalized not in ('enable', 'disable'):
        raise ValueError(f'Unknown Golden Gate profile mode: {mode}')
    config = plistlib.loads(pathlib.Path(source).read_bytes())
    updated = patch_config(
        config,
        enable=(normalized == 'enable'),
        kexts_dir=kexts_dir,
        kernel_patches=kernel_patches,
        drivers_dir=drivers_dir,
    )
    pathlib.Path(destination).write_bytes(plistlib.dumps(updated, sort_keys=False))


if __name__ == '__main__':
    main(sys.argv)
