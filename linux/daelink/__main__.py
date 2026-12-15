import shutil
import subprocess
import sys


def _missing(detail):
    """GTK 4 or PyGObject is not installed: say so where the user will see it (terminal and desktop)."""
    msg = ("Daelink needs Python 3 with GTK 4 (PyGObject). Run ./install.sh in the Daelink folder: it prints the "
           "exact command for this system. (" + detail + ")")
    print(msg, file=sys.stderr)
    for cmd in (["notify-send", "Daelink", msg], ["zenity", "--error", "--title=Daelink", "--text=" + msg],
                ["kdialog", "--error", msg], ["xmessage", msg]):
        if shutil.which(cmd[0]):
            try:
                subprocess.run(cmd, timeout=60)
                break
            except (OSError, subprocess.TimeoutExpired):
                pass
    return 1


if len(sys.argv) > 1 and sys.argv[1] == "laptop":  # no GTK needed for this
    from .laptops import cli
    sys.exit(cli(sys.argv[2:]))

try:
    from .app import main
except (ImportError, ValueError) as ex:  # no gi module, or no GTK 4 typelib
    sys.exit(_missing(str(ex)))

sys.exit(main())
