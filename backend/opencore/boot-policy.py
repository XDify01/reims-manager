"""Apply the Reims filesystem scan and Apple Secure Boot policy."""
import pathlib
import plistlib
import sys

source, destination = map(pathlib.Path, sys.argv[1:])
config = plistlib.loads(source.read_bytes())
config['Misc']['Security'].update(ScanPolicy=0x301, SecureBootModel='Disabled')
destination.write_bytes(plistlib.dumps(config, sort_keys=False))
