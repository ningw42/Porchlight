"""Throwaway #260: one private child, one explicit ephemeral Rex block, one WinUI window."""
import ctypes, hashlib, json, os, re, subprocess as sp, sys, tempfile, time, uuid, zipfile
from pathlib import Path

here = Path(__file__).resolve().parent
project = here.parent
archive = 'ghostty-vt-1.1.0-x86_64-windows-gnu.zip'
checksum = '60682358c929102311e06f73581359bbf2f14deeb6aa146ceb56d013755a2d7c'


def child(root):
    import msvcrt
    k = ctypes.windll.kernel32
    for handle in (-11, -10):
        h = k.GetStdHandle(handle)
        mode = ctypes.c_ulong()
        assert k.GetConsoleMode(h, ctypes.byref(mode))
        assert k.SetConsoleMode(h, mode.value | 4 if handle == -11 else (mode.value & ~31) | 0x200)
    def emit(s):
        print(s, end='', flush=True)
    def read(seconds):
        end = time.monotonic() + seconds
        result = ''
        while time.monotonic() < end:
            if msvcrt.kbhit(): result += msvcrt.getwch()
            else: time.sleep(.002)
        return result.encode().hex()
    def ack(tag, data='ok'):
        f = root / 'ack.tmp'
        f.write_text(str(data))
        f.replace(root / tag)
    emit('FIXTURE-260\r\n')
    ack('started', os.getpid())
    while True:
        path = root / 'command'
        if not path.exists():
            time.sleep(.005)
            continue
        tag, cmd = path.read_text().split(':')
        path.unlink()
        if cmd == 'seed':
            emit('\x1b[2J\x1b[H\x1b[3J')
            for i in range(1, 2101):
                emit(f'H{i:04d}:' + str(i % 10)*52 + '\n')
            emit('WRAP<' + 'abcdefghij'*14 + '>END\n')
            emit('\x1b[38;2;255;139;32mBOTTOM-2100\x1b[0m')
        elif cmd == 'alt':
            emit('\x1b[?1049h\x1b[?1h\x1b[?2004h\x1b[2J\x1b[H\x1b[2 q')
            emit('\x1b[38;2;55;227;154mALT-260\x1b[0m   \x1b[48;2;178;32;100m RGB \x1b[0m')
            emit('\x1b[3;4Hwide: 界語   combining: e\u0301   λ   →   🦊\x1b[6;12H')
        elif cmd == 'sync':
            emit('\x1b[?2026h\x1b[10;1HHELD-UPDATE')
        elif cmd == 'release':
            emit('\x1b[?2026l\x1b[11;1HRELEASED')
        elif cmd == 'normal':
            emit('\x1b[?2004l\x1b[?1l\x1b[?1049l|RETURNED')
        elif cmd == 'input':
            result = read(.6)
            ack(tag, result)
            emit('\x1b[8;1HINPUT-ACK')
            continue
        elif cmd == 'queries':
            read(.08)
            answers = {}
            for name, q in [('status','[5n'), ('cursor','[6n'), ('da1','[c'), ('da2','[>c'),
                            ('fg',']10;?\x07'), ('bg',']11;?\x07'), ('palette',']4;1;?\x07'),
                            ('kitty-key','[?u'), ('kitty-image','_Gi=91,a=q,t=d,f=24,s=1,v=1;AAAA\x1b\\')]:
                emit('\x1b' + q)
                answers[name] = read(.33)
            ack(tag, json.dumps(answers))
            emit('\nQUERIES-DONE')
            continue
        elif cmd == 'stream':
            for i in range(1, 401):
                emit(f'\nL{i:04d}:cut')
                if i == 25: ack('flowing')
                time.sleep(.005)
            emit('\nFLOW-DONE')
        elif cmd == 'grid':
            w,h = os.get_terminal_size()
            emit(f'\nGRID-{w}x{h}!')
        else: raise ValueError(cmd)
        ack(tag)


def run():
    if '--no-build' not in sys.argv:
        sp.run(['dotnet','build',project,'-c','Debug','-p:Platform=x64','-v:q'],check=True)
    out = next((project/'bin/x64/Debug').glob('net10*/win-x64/Porchlight.exe')).parent
    root = Path(tempfile.mkdtemp(prefix='rex260-PROTOTYPE-'))
    print('Evidence:', root, flush=True)
    z = Path(os.environ.get('REX260_ARCHIVE', root/archive))
    if not z.exists():
        sp.run(['curl.exe','-fsSL','https://release.files.ghostty.org/libghostty-vt/1.1.0/'+archive,'-o',z],check=True)
    if hashlib.sha256(z.read_bytes()).hexdigest() != checksum: raise ValueError('Ghostty zip checksum')
    with zipfile.ZipFile(z) as pack:
        (out/'ghostty-vt.dll').write_bytes(pack.read(archive[:-4]+'/bin/ghostty-vt.dll'))
    cli = ['rex.exe','--autostart=false']
    def rex(*args): return sp.check_output([*cli,*args],timeout=15).decode().strip()
    endpoint = json.loads(rex('whoami','--json'))['endpoint']
    if not re.fullmatch(r'npipe:////[.]/pipe/rex-[^/\\]+',endpoint): raise RuntimeError('requires local named pipe')
    cli.extend(['--server',endpoint])
    label = 'throwaway-260-'+uuid.uuid4().hex[:12]
    sid = rex('new',label,'--cwd',root,'--shell=none','--keep-open','--',sys.executable,'-I','-u',__file__,'--child',root)
    if not sid or len(sid.splitlines()) != 1: raise RuntimeError('unexpected creation result')
    try:
        print('Disposable:',label,'only; cleanup on interruption: rex kill',sid,flush=True)
        info = json.loads(rex('block','inspect','-s',sid,'--json'))
        assert info['session_id'] == sid
        block = info['block']['block_id']
        assert block
        for _ in range(150):
            if (root/'started').exists(): break
            time.sleep(.05)
        else: raise RuntimeError('child did not start: '+rex('capture','-s',sid,'-b',block,'--trim')[:500])
        env = dict(os.environ,REX260_DIR=str(root),REX260_PIPE=endpoint.split('/')[-1],REX260_SESSION=sid,REX260_BLOCK=block)
        r = sp.run([out/'Porchlight.exe'],cwd=out,env=env,timeout=135)
        if (root/'trace.txt').exists(): print((root/'trace.txt').read_text(encoding='utf-8'))
        r.check_returncode()
        if not (root/'done').exists(): raise RuntimeError('incomplete run')
    finally:
        rex('kill',sid)
        print('Removed',label)


if __name__ == '__main__':
    if '--child' in sys.argv: child(Path(sys.argv[-1]))
    else: run()
