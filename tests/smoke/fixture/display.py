"""Bounded real-core probe. Report only validated display facts, never raw console input."""
import ctypes
from ctypes import wintypes
import msvcrt
import re
import sys
import time

nonce = sys.argv[1]
k = ctypes.windll.kernel32


def enable(stream, flags, clear=0):
    handle = wintypes.HANDLE(msvcrt.get_osfhandle(stream.fileno()))
    mode = wintypes.DWORD()
    if not k.GetConsoleMode(handle, ctypes.byref(mode)) or not k.SetConsoleMode(handle, (mode.value | flags) & ~clear):
        raise ctypes.WinError()
    return handle, mode.value


def send(text):
    print(text, end='', flush=True)


def wait_for(pattern):
    expected = re.compile(pattern, re.IGNORECASE)
    deadline = time.monotonic() + 30
    tail = ''
    while time.monotonic() < deadline:
        if msvcrt.kbhit():
            tail = (tail + msvcrt.getwch())[-64:]
            match = expected.search(tail)
            if match:
                return match
        else:
            time.sleep(.01)
    raise TimeoutError('Missing display response')


def cell():
    send('\x1b[16t')
    height, width = wait_for(r'\x1b\[6;([1-9][0-9]{0,4});([1-9][0-9]{0,4})t').groups()
    return f'{width}x{height}'


ENABLE_PROCESSED_OUTPUT = 0x1
ENABLE_VIRTUAL_TERMINAL_PROCESSING = 0x4
ENABLE_VIRTUAL_TERMINAL_INPUT = 0x200
ENABLE_LINE_INPUT = 0x2
ENABLE_ECHO_INPUT = 0x4

output = enable(sys.stdout, ENABLE_PROCESSED_OUTPUT | ENABLE_VIRTUAL_TERMINAL_PROCESSING)
keyboard = enable(sys.stdin, ENABLE_VIRTUAL_TERMINAL_INPUT, ENABLE_LINE_INPUT | ENABLE_ECHO_INPUT)
try:
    send(f'ready {nonce}\n')
    wait_for('k')  # The viewer is attached, not just listed.
    send('\x1b[?2031h\x1b]11;?\x07')
    wait_for(r'\x1b\]11;rgb:1e1e/1e1e/2e2e')
    send(f'Mocha {nonce} {cell()}\n')
    wait_for(r'\x1b\[\?997;2n')  # Unsolicited: no CSI ? 996 n query.
    send('\x1b]11;?\x07')
    wait_for(r'\x1b\]11;rgb:efef/f1f1/f5f5')
    send(f'Latte {nonce} {cell()}\n')
    wait_for('q')
finally:
    send('\x1b[?2031l')
    k.SetConsoleMode(*keyboard)
    k.SetConsoleMode(*output)
