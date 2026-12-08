"""
A file manager for the phone: places, an address bar, back/forward/up, search as you type (Enter searches
subfolders or the whole phone), type filters, details or thumbnail view, a preview pane, sorting,
rename/delete/new folder, drag and Ctrl+C out, drop and Ctrl+V in.
Copy or move both ways; a move removes the original only after the copy is checked by size
(phone files are deleted, laptop files go to the Trash). Nothing goes through the internet.
"""
import os
import shutil
import subprocess
import tempfile
import threading
import time
import warnings

import gi

gi.require_version("Gtk", "4.0")
gi.require_version("Gdk", "4.0")
gi.require_version("GdkPixbuf", "2.0")
from gi.repository import Gdk, GdkPixbuf, Gio, GLib, GObject, Gtk, Pango  # noqa: E402

from . import adb, desktop  # noqa: E402
from . import files_model as fm  # noqa: E402
from .files_model import leaf, parent_dir, plural, q, size_text  # noqa: E402

warnings.filterwarnings("ignore", category=DeprecationWarning)

THUMB_DIR = os.path.join(GLib.get_user_cache_dir(), "Daelink", "thumbs")
SORTS = ["Newest first", "Oldest first", "Name A–Z", "Name Z–A", "Largest first", "Smallest first", "Folder"]


def default_save_to():
    base = GLib.get_user_special_dir(GLib.UserDirectory.DIRECTORY_DOWNLOAD) or os.path.join(os.path.expanduser("~"), "Downloads")
    return os.path.join(base, "Daelink")


class Row(GObject.Object):
    ticked = GObject.Property(type=bool, default=False)
    thumb = GObject.Property(type=Gdk.Texture)

    def __init__(self, entry, folder_text):
        super().__init__()
        self.entry, self.folder_text = entry, folder_text


class LocalRow(GObject.Object):
    def __init__(self, file, sub, size):
        super().__init__()
        self.file, self.sub, self.size = file, sub, size


def texture(pixbuf):
    return Gdk.Texture.new_for_pixbuf(pixbuf) if pixbuf is not None else None


def _tool_frame(file, px):
    """A frame from a video (or the first page of a PDF) through whichever helper the laptop has, else None."""
    out = os.path.join(tempfile.gettempdir(), "daelink-frame-%d-%d.png" % (os.getpid(), threading.get_ident()))
    ext = os.path.splitext(file)[1].lower()
    cmds = []
    if ext == ".pdf":
        if shutil.which("pdftoppm"):
            cmds.append((["pdftoppm", "-png", "-singlefile", "-f", "1", "-l", "1", "-scale-to", str(px), file, out[:-4]], out))
    else:
        if shutil.which("ffmpegthumbnailer"):
            cmds.append((["ffmpegthumbnailer", "-i", file, "-o", out, "-s", str(px)], out))
        if shutil.which("totem-video-thumbnailer"):
            cmds.append((["totem-video-thumbnailer", "-s", str(px), file, out], out))
        if shutil.which("ffmpeg"):
            cmds.append((["ffmpeg", "-v", "error", "-y", "-ss", "1", "-i", file, "-frames:v", "1",
                          "-vf", "scale=%d:-1" % px, out], out))
    for cmd, made in cmds:
        try:
            subprocess.run(cmd, stdin=subprocess.DEVNULL, stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL, timeout=30)
            if os.path.isfile(made) and os.path.getsize(made) > 0:
                pb = GdkPixbuf.Pixbuf.new_from_file(made)
                return pb
        except (OSError, subprocess.TimeoutExpired, GLib.Error):
            pass
        finally:
            try:
                os.remove(made)
            except OSError:
                pass
    return None


def make_image(file, px):
    """(pixbuf scaled to fit px and turned upright, original width, original height), or (None, 0, 0)."""
    ext = os.path.splitext(file)[1].lower()
    if ext in fm.PHOTO:
        try:
            fmt, w, h = GdkPixbuf.Pixbuf.get_file_info(file)
            if fmt is not None:
                pb = GdkPixbuf.Pixbuf.new_from_file_at_scale(file, px, px, True)
                return pb.apply_embedded_orientation() or pb, w, h
        except GLib.Error:
            pass
    pb = _tool_frame(file, px)
    if pb is not None and max(pb.get_width(), pb.get_height()) > px:
        s = px / max(pb.get_width(), pb.get_height())
        pb = pb.scale_simple(max(1, int(pb.get_width() * s)), max(1, int(pb.get_height() * s)), GdkPixbuf.InterpType.BILINEAR)
    return pb, 0, 0


class TransferWindow(Gtk.Window):
    def __init__(self, app, find_serial, settings):
        super().__init__(application=app, title="Daelink · Files")
        self.find_serial, self.settings = find_serial, settings
        self.add_css_class("daelink")
        self.set_default_size(1040, 660)
        self.preview_dir = os.path.join(tempfile.gettempdir(), "Daelink-preview-%d" % os.getuid())

        self.entries = []
        self.cwd, self.sd_root, self.view = fm.ROOT, None, ""
        self.serial_cache, self.serial_at = None, 0.0
        self.gen = self.preview_gen = 0
        self.results = self.rendering = self.running = self.cancelled = False
        self.list_cache, self.rows_by_path, self.ticked = {}, {}, set()
        self.back, self.forward = [], []
        self.preview_timer = 0
        self.preview_file = None
        self.places = list(fm.PLACES)
        self.busy_widgets = []

        root = Gtk.Box(orientation=Gtk.Orientation.VERTICAL, spacing=6)
        for side in ("top", "bottom", "start", "end"):
            getattr(root, "set_margin_" + side)(10)
        self.set_child(root)
        self.tabs = Gtk.Notebook(vexpand=True)
        root.append(self.tabs)
        self.from_tab = self._build_from()
        self.to_tab = self._build_to()
        self.tabs.append_page(self.from_tab, Gtk.Label(label="Phone  →  laptop"))
        self.tabs.append_page(self.to_tab, Gtk.Label(label="Laptop  →  phone"))
        self.tabs.connect("switch-page", lambda *_a: GLib.idle_add(self.apply_preview))

        bottom = Gtk.Box(orientation=Gtk.Orientation.HORIZONTAL, spacing=10)
        self.bar = Gtk.ProgressBar(hexpand=True, valign=Gtk.Align.CENTER)
        self.cancel = Gtk.Button(label="Stop", sensitive=False)
        self.cancel.connect("clicked", self._stop)
        bottom.append(self.bar)
        bottom.append(self.cancel)
        root.append(bottom)
        self.state = Gtk.Label(xalign=0, wrap=True)
        self.state.set_size_request(-1, 40)
        root.append(self.state)

        keys = Gtk.EventControllerKey()
        keys.set_propagation_phase(Gtk.PropagationPhase.CAPTURE)
        keys.connect("key-pressed", self._window_key)
        self.add_controller(keys)
        self.connect("close-request", self._close_request)
        self.connect("destroy", self._destroyed)

        self.apply_view()
        self.apply_preview()
        i = next((n for n, p in enumerate(self.places) if p[0] == settings.lastPlace), 0)
        self.place.set_selected(i)
        self.go(self.place_path(i))
        self._find_sd_card()

    # ---------- building ----------

    def _btn(self, text, action, tip=None, busy=True):
        b = Gtk.Button(label=text)
        b.connect("clicked", lambda _b: action())
        if tip:
            b.set_tooltip_text(tip)
        if busy:
            self.busy_widgets.append(b)
        return b

    @staticmethod
    def _hint(text):
        h = Gtk.Label(label=text, xalign=0, wrap=True)
        h.add_css_class("dl-hint")
        return h

    def _label_cell(self, get, xalign=0.0, ellipsize=True):
        f = Gtk.SignalListItemFactory()

        def setup(_f, item):
            lab = Gtk.Label(xalign=xalign)
            if ellipsize:
                lab.set_ellipsize(Pango.EllipsizeMode.MIDDLE)
            item.set_child(lab)
            self._row_menu(lab, item)

        f.connect("setup", setup)
        f.connect("bind", lambda _f, item: item.get_child().set_label(get(item.get_item())))
        return f

    def _row_menu(self, widget, item):
        """Right-click on a phone row: select it (if it is not already) and open the menu."""
        g = Gtk.GestureClick(button=3)

        def pressed(gesture, _n, x, y):
            pos = item.get_position()
            if pos != Gtk.INVALID_LIST_POSITION and not self.selection.is_selected(pos):
                self.selection.select_item(pos, True)
            self._popup_menu(widget, x, y)
            gesture.set_state(Gtk.EventSequenceState.CLAIMED)

        g.connect("pressed", pressed)
        widget.add_controller(g)

    def _build_from(self):
        page = Gtk.Box(orientation=Gtk.Orientation.VERTICAL, spacing=6)
        for side in ("top", "bottom", "start", "end"):
            getattr(page, "set_margin_" + side)(8)

        nav = Gtk.Box(orientation=Gtk.Orientation.HORIZONTAL, spacing=6)
        nav.append(self._btn("←", self.go_back, "Back (Alt+Left)"))
        nav.append(self._btn("→", self.go_forward, "Forward (Alt+Right)"))
        nav.append(self._btn("↑", self.go_up, "Up (Alt+Up or Backspace)"))
        self.place_model = Gtk.StringList.new([p[0] for p in self.places])
        self.place = Gtk.DropDown(model=self.place_model)
        self._place_handler = self.place.connect("notify::selected", lambda *_a: self.go(self.place_path(self.place.get_selected())))
        self.address = Gtk.Entry(hexpand=True)
        self.address.connect("activate", lambda *_a: self.go(self.from_pretty(self.address.get_text())))
        self.search = Gtk.SearchEntry(placeholder_text="Search names (Ctrl+F) · Enter digs deeper", width_request=250)
        self.search.connect("search-changed", lambda *_a: self.render())
        self.search.connect("activate", lambda *_a: self.deep_search())
        self.whole_phone = Gtk.CheckButton(label="Whole phone")
        self.whole_phone.connect("toggled", lambda *_a: (self.search.get_text().strip() or self.type_filter.get_selected() > 0) and self.deep_search())
        for w in (self.place, self.address, self.search, self.whole_phone):
            nav.append(w)
        self.busy_widgets += [self.address, self.search]
        page.append(nav)

        bar = Gtk.Box(orientation=Gtk.Orientation.HORIZONTAL, spacing=6)
        self.type_filter = Gtk.DropDown(model=Gtk.StringList.new(fm.TYPES))
        self.type_filter.connect("notify::selected", lambda *_a: self.render())
        self.sort = Gtk.DropDown(model=Gtk.StringList.new(SORTS))
        self.sort.connect("notify::selected", lambda *_a: self.render())
        self.view_mode = Gtk.DropDown(model=Gtk.StringList.new(["Details", "Thumbnails"]))
        self.view_mode.set_selected(1 if self.settings.filesThumbs else 0)
        self.view_mode.connect("notify::selected", self._view_changed)
        self.preview_on = Gtk.CheckButton(label="Preview pane", active=bool(self.settings.filesPreview))
        self.preview_on.connect("toggled", self._preview_toggled)
        for w in (self.type_filter, self.sort, self.view_mode, self.preview_on,
                  self._btn("Newest 10", lambda: self.pick(10)), self._btn("All", lambda: self.pick(1 << 60)),
                  self._btn("None", lambda: self.pick(0))):
            bar.append(w)
        self.pick_info = Gtk.Label(xalign=1, hexpand=True)
        self.pick_info.add_css_class("dl-muted")
        bar.append(self.pick_info)
        page.append(bar)

        self.store = Gio.ListStore(item_type=Row)
        self.selection = Gtk.MultiSelection(model=self.store)
        self.selection.connect("selection-changed", self._selection_changed)

        self.columns = Gtk.ColumnView(model=self.selection, show_row_separators=False, reorderable=False)
        tick = Gtk.SignalListItemFactory()

        def tick_setup(_f, item):
            item.set_child(Gtk.CheckButton())

        def tick_bind(_f, item):
            item.binding = item.get_item().bind_property("ticked", item.get_child(), "active",
                                                         GObject.BindingFlags.BIDIRECTIONAL | GObject.BindingFlags.SYNC_CREATE)

        tick.connect("setup", tick_setup)
        tick.connect("bind", tick_bind)
        tick.connect("unbind", lambda _f, item: item.binding.unbind())
        name = Gtk.SignalListItemFactory()

        def name_setup(_f, item):
            box = Gtk.Box(orientation=Gtk.Orientation.HORIZONTAL, spacing=6)
            box.append(Gtk.Image())
            box.append(Gtk.Label(xalign=0, ellipsize=Pango.EllipsizeMode.MIDDLE))
            item.set_child(box)
            self._row_menu(box, item)

        def name_bind(_f, item):
            e = item.get_item().entry
            img = item.get_child().get_first_child()
            img.set_from_icon_name("folder-symbolic" if e.dir else "text-x-generic-symbolic")
            img.get_next_sibling().set_label(leaf(e.path))

        name.connect("setup", name_setup)
        name.connect("bind", name_bind)
        self.columns.append_column(Gtk.ColumnViewColumn(title="", factory=tick, fixed_width=36))
        self.columns.append_column(Gtk.ColumnViewColumn(title="Name", factory=name, expand=True, resizable=True))
        self.columns.append_column(Gtk.ColumnViewColumn(
            title="Size", factory=self._label_cell(lambda r: "Folder" if r.entry.dir else size_text(r.entry.size), 1.0),
            fixed_width=90, resizable=True))
        self.columns.append_column(Gtk.ColumnViewColumn(
            title="Date modified", factory=self._label_cell(lambda r: r.entry.time_text), fixed_width=160, resizable=True))
        self.folder_col = Gtk.ColumnViewColumn(title="Folder", factory=self._label_cell(lambda r: r.folder_text),
                                               fixed_width=220, resizable=True, visible=False)
        self.columns.append_column(self.folder_col)
        self.columns.connect("activate", lambda *_a: self.open_entry())

        grid_f = Gtk.SignalListItemFactory()

        def grid_setup(_f, item):
            box = Gtk.Box(orientation=Gtk.Orientation.VERTICAL, spacing=2, width_request=fm.THUMB_PX + 24)
            over = Gtk.Overlay()
            pic = Gtk.Picture(width_request=fm.THUMB_PX, height_request=fm.THUMB_PX, can_shrink=True)
            icon = Gtk.Image(pixel_size=48)
            stack = Gtk.Stack()
            stack.add_named(icon, "icon")
            stack.add_named(pic, "pic")
            over.set_child(stack)
            over.add_overlay(Gtk.CheckButton(halign=Gtk.Align.START, valign=Gtk.Align.START))
            box.append(over)
            box.append(Gtk.Label(ellipsize=Pango.EllipsizeMode.MIDDLE, max_width_chars=14, lines=2, wrap=True,
                                 wrap_mode=Pango.WrapMode.CHAR, justify=Gtk.Justification.CENTER))
            item.set_child(box)
            self._row_menu(box, item)

        def grid_show(item):
            row = item.get_item()
            if row is None:
                return
            stack = item.get_child().get_first_child().get_child()
            if row.thumb is not None:
                stack.get_child_by_name("pic").set_paintable(row.thumb)
                stack.set_visible_child_name("pic")
            else:
                stack.get_child_by_name("icon").set_from_icon_name("folder" if row.entry.dir else "text-x-generic")
                stack.set_visible_child_name("icon")

        def grid_bind(_f, item):
            row = item.get_item()
            over = item.get_child().get_first_child()
            check = over.get_last_child()
            item.binding = row.bind_property("ticked", check, "active",
                                             GObject.BindingFlags.BIDIRECTIONAL | GObject.BindingFlags.SYNC_CREATE)
            item.thumb_handler = row.connect("notify::thumb", lambda *_a: grid_show(item))
            item.bound_row = row
            item.get_child().get_last_child().set_label(leaf(row.entry.path))
            grid_show(item)

        def grid_unbind(_f, item):
            item.binding.unbind()
            item.bound_row.disconnect(item.thumb_handler)
            item.bound_row = None

        grid_f.connect("setup", grid_setup)
        grid_f.connect("bind", grid_bind)
        grid_f.connect("unbind", grid_unbind)
        self.grid = Gtk.GridView(model=self.selection, factory=grid_f, max_columns=12)
        self.grid.connect("activate", lambda *_a: self.open_entry())

        for view in (self.columns, self.grid):
            k = Gtk.EventControllerKey()
            k.connect("key-pressed", self._list_key)
            view.add_controller(k)
            drag = Gtk.DragSource(actions=Gdk.DragAction.COPY)
            drag.connect("prepare", self._drag_prepare)
            view.add_controller(drag)

        self.view_stack = Gtk.Stack()
        self.view_stack.add_named(Gtk.ScrolledWindow(child=self.columns), "details")
        self.view_stack.add_named(Gtk.ScrolledWindow(child=self.grid), "thumbs")
        frame = Gtk.Frame(child=self.view_stack, hexpand=True, vexpand=True)

        self.preview = self._build_preview()
        self.from_split = Gtk.Box(orientation=Gtk.Orientation.HORIZONTAL, spacing=6, vexpand=True)
        self.from_split.append(frame)
        page.append(self.from_split)

        save = Gtk.Box(orientation=Gtk.Orientation.HORIZONTAL, spacing=6)
        save.append(Gtk.Label(label="Save to"))
        self.save_to = Gtk.Entry(hexpand=True, text=self.settings.saveTo if (self.settings.saveTo or "").strip() else default_save_to())
        save.append(self.save_to)
        save.append(self._btn("Change...", lambda: self._choose_folder("Where should the phone's files go?", self.save_to.get_text(),
                                                                   lambda p: self.save_to.set_text(p))))
        self.busy_widgets.append(self.save_to)
        page.append(save)

        go = Gtk.Box(orientation=Gtk.Orientation.HORIZONTAL, spacing=12)
        self.pull_copy = Gtk.CheckButton(label="Copy", active=True)
        self.pull_move = Gtk.CheckButton(label="Move", group=self.pull_copy)
        self.open_when_done = Gtk.CheckButton(label="Open the folder when done", active=True)
        self.pull_go = Gtk.Button(label="Copy to laptop", halign=Gtk.Align.END, hexpand=True, sensitive=False)
        self.pull_go.add_css_class("dl-primary")
        self.pull_go.connect("clicked", lambda *_a: self.pull())
        self.pull_move.connect("toggled", lambda b: self.pull_go.set_label("Move to laptop" if b.get_active() else "Copy to laptop"))
        for w in (self.pull_copy, self.pull_move, self.open_when_done, self.pull_go):
            go.append(w)
        self.busy_widgets += [self.pull_copy, self.pull_move]
        page.append(go)
        page.append(self._hint("Tick files, or just select them. Move deletes each file from the phone once its copy here is "
                               "checked. Drag files out, or press Ctrl+C and paste anywhere."))
        self._build_menu()
        return page

    def _build_preview(self):
        box = Gtk.Box(orientation=Gtk.Orientation.VERTICAL, width_request=300)
        self.preview_image = Gtk.Picture(can_shrink=True, vexpand=True)
        self.preview_text = Gtk.TextView(editable=False, monospace=True, wrap_mode=Gtk.WrapMode.WORD_CHAR, cursor_visible=False)
        self.preview_stack = Gtk.Stack(vexpand=True)
        self.preview_stack.add_named(self.preview_image, "image")
        self.preview_stack.add_named(Gtk.ScrolledWindow(child=self.preview_text), "text")
        self.preview_open = Gtk.Button(label="Open on this laptop", visible=False)
        self.preview_open.connect("clicked", lambda *_a: self.open_entry())
        self.preview_info = Gtk.Label(xalign=0, yalign=0, wrap=True, wrap_mode=Pango.WrapMode.WORD_CHAR, selectable=False)
        self.preview_info.set_size_request(-1, 92)
        for side in ("top", "start", "end"):
            getattr(self.preview_info, "set_margin_" + side)(8)
        box.append(self.preview_stack)
        box.append(self.preview_open)
        box.append(self.preview_info)
        return Gtk.Frame(child=box)

    def _build_to(self):
        page = Gtk.Box(orientation=Gtk.Orientation.VERTICAL, spacing=6)
        for side in ("top", "bottom", "start", "end"):
            getattr(page, "set_margin_" + side)(8)
        top = Gtk.Box(orientation=Gtk.Orientation.HORIZONTAL, spacing=6)
        top.append(self._btn("Add files...", self._add_files))
        top.append(self._btn("Add folder...", lambda: self._choose_folder("Folder to send to the phone", None, lambda p: self.add_local([p]))))
        top.append(self._btn("Remove", self._remove_local))
        top.append(self._btn("Clear", lambda: (self.local_store.remove_all(), self.update_send())))
        top.append(self._hint("or drop files and folders here, or paste them (Ctrl+V)"))
        page.append(top)

        self.local_store = Gio.ListStore(item_type=LocalRow)
        self.local_sel = Gtk.MultiSelection(model=self.local_store)
        self.local_sel.connect("selection-changed", lambda *_a: self._restart_preview())
        self.local_view = Gtk.ColumnView(model=self.local_sel)

        def cell(get, xalign=0.0):
            f = Gtk.SignalListItemFactory()
            f.connect("setup", lambda _f, item: item.set_child(Gtk.Label(xalign=xalign, ellipsize=Pango.EllipsizeMode.MIDDLE)))
            f.connect("bind", lambda _f, item: item.get_child().set_label(get(item.get_item())))
            return f

        self.local_view.append_column(Gtk.ColumnViewColumn(
            title="Name", factory=cell(lambda r: (r.sub + "/" if r.sub else "") + os.path.basename(r.file)), expand=True, resizable=True))
        self.local_view.append_column(Gtk.ColumnViewColumn(title="Size", factory=cell(lambda r: size_text(r.size), 1.0), fixed_width=90))
        self.local_view.append_column(Gtk.ColumnViewColumn(title="From", factory=cell(lambda r: os.path.dirname(r.file)),
                                                           fixed_width=320, resizable=True))
        k = Gtk.EventControllerKey()
        k.connect("key-pressed", self._local_key)
        self.local_view.add_controller(k)
        drop = Gtk.DropTarget.new(Gdk.FileList, Gdk.DragAction.COPY)
        drop.connect("drop", lambda _t, value, _x, _y: self.add_local([f.get_path() for f in value.get_files() if f.get_path()]) or True)
        page.add_controller(drop)
        self.to_split = Gtk.Box(orientation=Gtk.Orientation.HORIZONTAL, spacing=6, vexpand=True)
        self.to_split.append(Gtk.Frame(child=Gtk.ScrolledWindow(child=self.local_view), hexpand=True, vexpand=True))
        page.append(self.to_split)

        send = Gtk.Box(orientation=Gtk.Orientation.HORIZONTAL, spacing=6)
        send.append(Gtk.Label(label="Send to"))
        self.send_to = Gtk.Entry(width_request=300, text=self.settings.sendTo if (self.settings.sendTo or "").strip() else "Download")
        self.send_places = Gtk.StringList.new(["Pick a folder..."] + fm.SEND_PLACES)
        self.send_pick = Gtk.DropDown(model=self.send_places)

        def picked(*_a):
            i = self.send_pick.get_selected()
            if i > 0:
                self.send_to.set_text(self.send_places.get_string(i))
                self.send_pick.set_selected(0)

        self.send_pick.connect("notify::selected", picked)
        send.append(self.send_to)
        send.append(self.send_pick)
        send.append(self._hint("Pick a folder or type one, e.g. Documents/School"))
        self.busy_widgets.append(self.send_to)
        page.append(send)

        go = Gtk.Box(orientation=Gtk.Orientation.HORIZONTAL, spacing=12)
        self.push_copy = Gtk.CheckButton(label="Copy", active=True)
        self.push_move = Gtk.CheckButton(label="Move", group=self.push_copy)
        self.push_go = Gtk.Button(label="Send to phone", halign=Gtk.Align.END, hexpand=True, sensitive=False)
        self.push_go.add_css_class("dl-primary")
        self.push_go.connect("clicked", lambda *_a: self.push())
        self.push_move.connect("toggled", lambda b: self.push_go.set_label("Move to phone" if b.get_active() else "Send to phone"))
        for w in (self.push_copy, self.push_move, self.push_go):
            go.append(w)
        self.busy_widgets += [self.push_copy, self.push_move]
        page.append(go)
        page.append(self._hint("Photos and videos show up in the phone's Gallery. Move sends each laptop file to the Trash once "
                               "its phone copy is checked."))
        return page

    def _build_menu(self):
        self.actions = Gio.SimpleActionGroup()
        menu = Gio.Menu()
        sections = [
            [("open", "Open", self.open_entry), ("copy", "Copy (paste anywhere on the laptop)", self.copy_to_clipboard),
             ("save", "Copy to the Save to folder", self.pull),
             ("location", "Open file location", lambda: self.selected() and self.go(parent_dir(self.selected()[0].path)))],
            [("rename", "Rename", self.rename), ("delete", "Delete from phone", self.delete_selected),
             ("newdir", "New folder", self.new_folder)],
            [("path", "Copy path", lambda: self.selected() and Gdk.Display.get_default().get_clipboard().set(self.selected()[0].path)),
             ("refresh", "Refresh", lambda: self.refresh(True))],
        ]
        for section in sections:
            sec = Gio.Menu()
            for name, label, fn in section:
                a = Gio.SimpleAction.new(name, None)
                a.connect("activate", lambda _a, _p, fn=fn: fn())
                self.actions.add_action(a)
                sec.append(label, "f." + name)
            menu.append_section(None, sec)
        self.insert_action_group("f", self.actions)
        self.menu = Gtk.PopoverMenu.new_from_model(menu)
        self.menu.set_has_arrow(False)
        self.menu.set_parent(self.view_stack)

    def _popup_menu(self, widget, x, y):
        sel = self.selected()
        one, some, idle = len(sel) == 1, len(sel) > 0, not self.running
        enabled = {"open": one and idle, "copy": some and idle and all(not e.dir or e is sel[0] for e in sel),
                   "location": self.results and one, "rename": one and idle, "delete": some and idle,
                   "newdir": idle and not self.results, "path": one, "refresh": True}
        enabled["save"] = enabled["copy"]
        for name, on in enabled.items():
            self.actions.lookup_action(name).set_enabled(bool(on))
        # Where the click was, in the list's coordinates. The call returns (x, y) or (ok, x, y) depending on the
        # GTK bindings in use, and nothing when the row is no longer on screen.
        try:
            r = widget.translate_coordinates(self.view_stack, x, y)
        except (AttributeError, TypeError):
            r = None
        r = tuple(r) if isinstance(r, (tuple, list)) else ()
        if len(r) == 3 and not r[0]:
            r = ()
        px, py = (r[-2], r[-1]) if len(r) >= 2 else (10, 10)
        rect = Gdk.Rectangle()
        rect.x, rect.y, rect.width, rect.height = int(px), int(py), 1, 1
        self.menu.set_pointing_to(rect)
        self.menu.popup()

    # ---------- small helpers ----------

    def ui(self, fn, *args):
        """Run fn on the UI thread (ignored once the window is gone)."""
        def call():
            if self.gen >= 0:
                fn(*args)
            return False
        GLib.idle_add(call)

    def say(self, text):
        self.ui(self.state.set_label, text)

    def progress(self, done, total):
        self.ui(self.bar.set_fraction, min(1.0, done / max(1, total)))

    def serial(self):
        """The phone's adb serial, looked up at most every 10 seconds (each lookup runs adb devices)."""
        if self.serial_cache is not None and time.monotonic() - self.serial_at < 10:
            return self.serial_cache
        self.serial_cache, self.serial_at = self.find_serial(), time.monotonic()
        return self.serial_cache

    def _confirm(self, text, on_ok):
        d = Gtk.Window(title="Daelink", transient_for=self, modal=True, resizable=False)
        d.add_css_class("daelink")
        box = Gtk.Box(orientation=Gtk.Orientation.VERTICAL, spacing=12)
        for side in ("top", "bottom", "start", "end"):
            getattr(box, "set_margin_" + side)(16)
        box.append(Gtk.Label(label=text, wrap=True, max_width_chars=52, xalign=0))
        row = Gtk.Box(orientation=Gtk.Orientation.HORIZONTAL, spacing=8, halign=Gtk.Align.END)
        ok, no = Gtk.Button(label="OK"), Gtk.Button(label="Cancel")
        ok.connect("clicked", lambda *_a: (d.destroy(), on_ok()))
        no.connect("clicked", lambda *_a: d.destroy())
        row.append(ok)
        row.append(no)
        box.append(row)
        d.set_child(box)
        d.set_focus(no)
        d.present()

    def _prompt(self, title, label, value, on_ok):
        d = Gtk.Window(title=title, transient_for=self, modal=True, resizable=False)
        d.add_css_class("daelink")
        box = Gtk.Box(orientation=Gtk.Orientation.VERTICAL, spacing=8)
        for side in ("top", "bottom", "start", "end"):
            getattr(box, "set_margin_" + side)(14)
        box.append(Gtk.Label(label=label, xalign=0))
        entry = Gtk.Entry(text=value, width_request=352)
        box.append(entry)
        row = Gtk.Box(orientation=Gtk.Orientation.HORIZONTAL, spacing=8, halign=Gtk.Align.END)
        ok, no = Gtk.Button(label="OK"), Gtk.Button(label="Cancel")
        ok.add_css_class("dl-primary")

        def done(*_a):
            text = entry.get_text().strip()
            d.destroy()
            on_ok(text)

        ok.connect("clicked", done)
        entry.connect("activate", done)
        no.connect("clicked", lambda *_a: d.destroy())
        row.append(ok)
        row.append(no)
        box.append(row)
        d.set_child(box)
        d.present()
        entry.grab_focus()
        dot = value.rfind(".")
        entry.select_region(0, dot if dot > 0 else -1)

    def _choose_folder(self, title, start, on_pick):
        d = Gtk.FileChooserNative.new(title, self, Gtk.FileChooserAction.SELECT_FOLDER, "Choose", "Cancel")
        if start and os.path.isdir(start):
            d.set_current_folder(Gio.File.new_for_path(start))

        def response(dialog, code):
            if code == Gtk.ResponseType.ACCEPT and dialog.get_file() is not None and dialog.get_file().get_path():
                on_pick(dialog.get_file().get_path())
            self._chooser = None

        d.connect("response", response)
        self._chooser = d  # keep it alive while it is open
        d.show()

    def _add_files(self):
        d = Gtk.FileChooserNative.new("Files to send to the phone", self, Gtk.FileChooserAction.OPEN, "Add", "Cancel")
        d.set_select_multiple(True)

        def response(dialog, code):
            if code == Gtk.ResponseType.ACCEPT:
                files = dialog.get_files()
                self.add_local([files.get_item(i).get_path() for i in range(files.get_n_items()) if files.get_item(i).get_path()])
            self._chooser = None

        d.connect("response", response)
        self._chooser = d
        d.show()

    # ---------- keys ----------

    def _typing(self):
        f = self.get_focus()
        return isinstance(f, (Gtk.Text, Gtk.Entry, Gtk.SearchEntry))

    def _window_key(self, _c, keyval, _code, state):
        ctrl, alt, shift = (bool(state & m) for m in (Gdk.ModifierType.CONTROL_MASK, Gdk.ModifierType.ALT_MASK, Gdk.ModifierType.SHIFT_MASK))
        key = Gdk.keyval_to_lower(keyval)
        if ctrl and not alt and key == Gdk.KEY_f:
            self.tabs.set_current_page(0)
            self.search.grab_focus()
            return True
        if self.tabs.get_current_page() != 0 or self._typing():
            if keyval == Gdk.KEY_Escape and self.get_focus() is not None and self.search.is_ancestor(self) and \
                    self.get_focus().is_ancestor(self.search):
                self.search.set_text("")
                return True
            return False
        if alt and keyval == Gdk.KEY_Left:
            self.go_back()
        elif alt and keyval == Gdk.KEY_Right:
            self.go_forward()
        elif alt and keyval == Gdk.KEY_Up:
            self.go_up()
        elif alt and key == Gdk.KEY_p:
            self.preview_on.set_active(not self.preview_on.get_active())
        elif ctrl and shift and key == Gdk.KEY_n:
            self.new_folder()
        elif keyval == Gdk.KEY_F5:
            self.refresh(True)
        else:
            return False
        return True

    def _list_key(self, _c, keyval, _code, state):
        ctrl = bool(state & Gdk.ModifierType.CONTROL_MASK)
        if keyval == Gdk.KEY_BackSpace:
            self.go_up()
        elif keyval in (Gdk.KEY_Delete, Gdk.KEY_KP_Delete):
            self.delete_selected()
        elif keyval == Gdk.KEY_F2:
            self.rename()
        elif ctrl and Gdk.keyval_to_lower(keyval) == Gdk.KEY_c:
            self.copy_to_clipboard()
        else:
            return False
        return True

    def _local_key(self, _c, keyval, _code, state):
        if keyval in (Gdk.KEY_Delete, Gdk.KEY_KP_Delete):
            self._remove_local()
            return True
        if state & Gdk.ModifierType.CONTROL_MASK and Gdk.keyval_to_lower(keyval) == Gdk.KEY_v:
            clip = Gdk.Display.get_default().get_clipboard()

            def got(c, result):
                try:
                    value = c.read_value_finish(result)
                except GLib.Error:
                    return
                self.add_local([f.get_path() for f in value.get_files() if f.get_path()])

            clip.read_value_async(Gdk.FileList, GLib.PRIORITY_DEFAULT, None, got)
            return True
        return False

    # ---------- navigation ----------

    def place_path(self, i):
        if i >= len(fm.PLACES):
            return self.sd_root or fm.ROOT  # "SD card"
        rel = fm.PLACES[i][1]
        return rel if rel.startswith("*") else fm.ROOT if rel == "" else fm.ROOT + "/" + rel

    def _find_sd_card(self):
        def work():
            serial = self.serial()
            if serial is None:
                return
            found = next((l.strip() for l in adb.shell(serial, "ls -d /storage/*-* 2>/dev/null").split("\n")
                          if l.strip().startswith("/storage/")), None)
            if found:
                self.ui(add, found)

        def add(found):
            if self.sd_root is not None:
                return
            self.sd_root = found
            self.place_model.append("SD card")
            self.send_places.append("SD card/Daelink")

        threading.Thread(target=work, daemon=True).start()

    def pretty(self, p):
        if p == "*recent":
            return "Recent"
        if p.startswith("*search"):
            return "Search results"
        if self.sd_root is not None and p.startswith(self.sd_root):
            return "SD card" + p[len(self.sd_root):].replace("/", " › ")
        return "Phone" + (p[len(fm.ROOT):] if p.startswith(fm.ROOT) else p).replace("/", " › ")

    def short(self, directory):
        """A folder as the place it is in plus the rest, e.g. "WhatsApp images › Sent", for the Folder column."""
        best, length = None, 0
        for i in range(1, len(fm.PLACES)):
            p = self.place_path(i)
            if len(p) > length and (directory == p or directory.startswith(p + "/")):
                best, length = fm.PLACES[i][0], len(p)
        return self.pretty(directory) if best is None else best + directory[length:].replace("/", " › ")

    def from_pretty(self, text):
        text = text.strip()
        if text.startswith("/"):
            return text.rstrip("/") or "/"
        for ch in "›\\>":
            text = text.replace(ch, "/")
        parts = [x.strip() for x in text.split("/") if x.strip()]
        root = fm.ROOT
        if parts and parts[0].lower() == "sd card" and self.sd_root is not None:
            root = self.sd_root
            parts.pop(0)
        elif parts and parts[0].lower() == "phone":
            parts.pop(0)
        return root if not parts else root + "/" + "/".join(parts)

    def go(self, directory):
        if directory != self.view and self.view != "":
            self.back.append(self.view)
            self.forward.clear()
        self.open_dir(directory)

    def go_back(self):
        if self.back:
            self.forward.append(self.view)
            self.open_dir(self.back.pop())

    def go_forward(self):
        if self.forward:
            self.back.append(self.view)
            self.open_dir(self.forward.pop())

    def go_up(self):
        if self.view.startswith("*"):
            self.go_back()
        elif self.view not in (fm.ROOT, self.sd_root):
            self.go(parent_dir(self.view))

    def refresh(self, hard):
        if hard:
            self.list_cache.pop(self.view, None)
        if self.view.startswith("*search"):
            self.deep_search()
        else:
            self.open_dir(self.view)

    def open_dir(self, directory, note=None):
        """Shows a folder (or Recent): cached listing at once, then a fresh one from the phone."""
        if self.view.startswith("*search") and not directory.startswith("*search") and self.search.get_text():
            self.view = directory
            self.search.set_text("")
        self.view = directory
        self.results = directory.startswith("*")
        if not directory.startswith("*"):
            self.cwd = directory
        self.address.set_text(self.pretty(directory))
        self.ticked.clear()
        i = self.place.get_selected()
        if i < len(fm.PLACES) and self.place_path(i) == directory:
            self.settings.lastPlace = fm.PLACES[i][0]
        self.entries = self.list_cache.get(directory, [])
        self.render()
        if directory.startswith("*search"):
            return
        self.say("Reading " + self.pretty(directory) + "...")
        started = time.monotonic()

        def work():
            serial = self.serial()
            if serial is None:
                out = None
            elif directory == "*recent":
                out = adb.run_wait(90000, "-s", serial, "shell", fm.recent_command())
            else:
                out = adb.run_wait(60000, "-s", serial, "shell", fm.list_command(directory))
            self.ui(done, out)

        def done(out):
            if directory != self.view:
                return  # the user moved on
            if out is None:
                self.say("Connect to the phone first (Connect by cable in the Daelink panel).")
                return
            found = fm.parse(out)
            if directory == "*recent":
                found = sorted(found, key=lambda e: -e.secs)[:400]
            self.list_cache[directory] = self.entries = found
            self.render()
            if note is not None:
                self.say(note)  # the result of a rename, delete or new folder stays on screen
                return
            files = sum(1 for e in found if not e.dir)
            dirs = len(found) - files
            secs = "%.1f" % (time.monotonic() - started)
            if not found:
                self.say("Nothing new on the phone in the last 3 weeks." if directory == "*recent"
                         else "This folder is empty, or this phone doesn't have it.")
            elif directory == "*recent":
                self.say("The %d newest files from the last 3 weeks, read in %s s. Double-click to open, tick to copy." % (files, secs))
            else:
                self.say("%d file%s%s, read in %s s. Double-click to open, tick to copy." % (
                    files, plural(files), " and %d folder%s" % (dirs, plural(dirs)) if dirs else "", secs))

        threading.Thread(target=work, daemon=True).start()

    def deep_search(self):
        """Enter in the search box: search every subfolder of this place, or the whole phone (and SD card)."""
        term = self.search.get_text().strip().replace("*", "")
        kind = self.type_filter.get_selected()
        exts = fm.type_exts(kind)
        if not term and exts is None:
            self.say("Type part of a name, or pick a type, then press Enter.")
            return
        whole = self.whole_phone.get_active() or self.view.startswith("*")
        scope = (fm.ROOT + " " + q(self.sd_root) if self.sd_root else fm.ROOT) if whole else q(self.cwd)
        where = "the whole phone" if whole else self.pretty(self.cwd)
        key = "*search:%s:%s:%d" % (where, term, kind)
        if self.view != key:
            if self.view != "":
                self.back.append(self.view)
            self.forward.clear()
        self.view, self.results = key, True
        self.address.set_text('Search: "%s" in %s' % (term, where))
        self.entries = []
        self.ticked.clear()
        self.render()
        self.say("Searching " + where + "...")
        started = time.monotonic()

        def work():
            serial = self.serial()
            out = None if serial is None else adb.run_wait(120000, "-s", serial, "shell", fm.search_command(scope, term, exts))
            self.ui(done, out)

        def done(out):
            if self.view != key:
                return
            if out is None:
                self.say("Connect to the phone first.")
                return
            found = sorted(fm.parse(out), key=lambda e: -e.secs)[:2000]
            self.list_cache[key] = self.entries = found
            self.render()
            self.say("Found %d%s in %s in %.1f s." % (len(found), "+" if len(found) == 2000 else "", where, time.monotonic() - started))

        threading.Thread(target=work, daemon=True).start()

    def render(self):
        """Applies the live name filter, the type filter and the sort, keeping ticks."""
        term = "" if self.view.startswith("*search") else self.search.get_text().strip().lower()
        exts = fm.type_exts(self.type_filter.get_selected())
        shown = self.entries
        if term:
            shown = [e for e in shown if term in leaf(e.path).lower()]
        if exts is not None:
            shown = [e for e in shown if (not self.results if e.dir else e.ext in exts)]
        mode = self.sort.get_selected()
        key, reverse = {
            0: (lambda e: e.secs, True), 1: (lambda e: e.secs, False),
            2: (lambda e: leaf(e.path).lower(), False), 3: (lambda e: leaf(e.path).lower(), True),
            4: (lambda e: e.size, True), 5: (lambda e: e.size, False), 6: (lambda e: parent_dir(e.path), False),
        }.get(mode, (lambda e: e.secs, True))
        ordered = sorted(shown, key=key, reverse=reverse)
        ordered = [e for e in ordered if e.dir] + [e for e in ordered if not e.dir]

        self.rendering = True
        self.gen += 1
        old = self.rows_by_path
        self.rows_by_path = {}
        rows = []
        for e in ordered:
            row = Row(e, self.short(parent_dir(e.path)) if self.results else "")
            row.ticked = e.path in self.ticked
            prev = old.get(e.path)
            if prev is not None and prev.thumb is not None and fm.thumb_key(prev.entry) == fm.thumb_key(e):
                row.thumb = prev.thumb
            row.connect("notify::ticked", self._tick_changed)
            rows.append(row)
            self.rows_by_path[e.path] = row
        self.store.splice(0, self.store.get_n_items(), rows)
        self.folder_col.set_visible(self.results)
        self.rendering = False
        self.update_pick()
        if self.preview_on.get_active():
            self._restart_preview()
        if self.view_mode.get_selected() == 1:
            want = [e for e in ordered if not e.dir and (e.ext in fm.PHOTO or e.ext in fm.VIDEO)][:150]
            self._load_thumbs(want, self.gen)

    def _tick_changed(self, row, _pspec):
        if self.rendering:
            return
        (self.ticked.add if row.ticked else self.ticked.discard)(row.entry.path)
        self.update_pick()

    def _view_changed(self, *_a):
        self.settings.filesThumbs = self.view_mode.get_selected() == 1
        self.apply_view()

    def apply_view(self):
        self.view_stack.set_visible_child_name("thumbs" if self.view_mode.get_selected() == 1 else "details")
        self.render()

    def _preview_toggled(self, *_a):
        self.settings.filesPreview = self.preview_on.get_active()
        self.apply_preview()

    def apply_preview(self):
        """The preview pane sits beside whichever tab is showing."""
        split = self.from_split if self.tabs.get_current_page() == 0 else self.to_split
        parent = self.preview.get_parent()
        if parent is not split:
            if parent is not None:
                parent.remove(self.preview)
            split.append(self.preview)
        self.preview.set_visible(self.preview_on.get_active())
        if self.preview_on.get_active():
            self.show_preview()
        return False

    def pick(self, n):
        self.ticked.clear()
        self.rendering = True
        i = 0
        for pos in range(self.store.get_n_items()):
            row = self.store.get_item(pos)
            on = not row.entry.dir and i < n
            if on:
                i += 1
                self.ticked.add(row.entry.path)
            row.ticked = on
        self.rendering = False
        self.update_pick()

    def selected(self):
        bits = self.selection.get_selection()
        return [self.store.get_item(bits.get_nth(i)).entry for i in range(bits.get_size())]

    def chosen(self):
        """Ticked items, or the selected ones when nothing is ticked."""
        t = [e for e in self.entries if e.path in self.ticked]
        return t or self.selected()

    def _selection_changed(self, *_a):
        self._restart_preview()
        self.update_pick()

    def update_pick(self):
        c = self.chosen()
        shown = self.store.get_n_items()
        text = "%d item%s" % (shown, plural(shown))
        if c:
            text += " · %d %s · %s%s" % (len(c), "ticked" if self.ticked else "selected", size_text(sum(e.size for e in c)),
                                         " + folders" if any(e.dir for e in c) else "")
        self.pick_info.set_label(text)
        self.pull_go.set_sensitive(bool(c) and not self.running)

    # ---------- thumbnails and preview ----------

    def _load_thumbs(self, entries, my_gen):
        """Fills in thumbnails for the visible list, newest first. Each is made once and kept in the cache folder,
        so a folder seen before shows at once."""
        def work():
            os.makedirs(THUMB_DIR, exist_ok=True)
            serial = None
            for e in entries:
                if my_gen != self.gen:
                    return
                key = fm.thumb_key(e)
                file = os.path.join(THUMB_DIR, key + ".png")
                pb = None
                try:
                    if os.path.isfile(file):
                        pb = GdkPixbuf.Pixbuf.new_from_file(file)
                    elif e.size <= fm.THUMB_MAX_BYTES:
                        serial = serial or self.serial()
                        if serial is None:
                            return
                        tmp = os.path.join(tempfile.gettempdir(), "daelink-thumb-%d-%s%s" % (os.getuid(), key, e.ext))
                        adb.run_wait(120000, "-s", serial, "pull", e.path, tmp)
                        if os.path.isfile(tmp):
                            pb = make_image(tmp, fm.THUMB_PX)[0]
                            try:
                                os.remove(tmp)
                            except OSError:
                                pass
                            if pb is not None and "/private/" not in e.path.lower():
                                pb.savev(file, "png", [], [])
                except (GLib.Error, OSError):
                    pb = None
                if pb is not None:
                    self.ui(show, e, texture(pb), my_gen)

        def show(e, tex, g):
            row = self.rows_by_path.get(e.path)
            if g == self.gen and row is not None:
                row.thumb = tex

        threading.Thread(target=work, daemon=True).start()

    def _restart_preview(self):
        if self.preview_timer:
            GLib.source_remove(self.preview_timer)

        def fire():
            self.preview_timer = 0
            self.show_preview()
            return False

        self.preview_timer = GLib.timeout_add(220, fire)

    def _local_selected(self):
        bits = self.local_sel.get_selection()
        return [self.local_store.get_item(bits.get_nth(i)) for i in range(bits.get_size())]

    def show_preview(self):
        if not self.preview_on.get_active():
            return
        self.preview_gen += 1
        mine = self.preview_gen
        self.preview_open.set_visible(False)
        if self.tabs.get_current_page() == 1:
            sel = self._local_selected()
            n = self.local_store.get_n_items()
            if len(sel) != 1:
                self.preview_none("%d file%s to send" % (n, plural(n)))
                return
            l = sel[0]
            try:
                mtime = os.path.getmtime(l.file)
            except OSError:
                mtime = 0
            self._render_preview(l.file, os.path.basename(l.file), l.size, fm.when(mtime), os.path.dirname(l.file))
            return
        sel = self.selected()
        if len(sel) != 1:
            self.preview_none("Select a file to preview it." if not sel else
                              "%d items selected · %s" % (len(sel), size_text(sum(x.size for x in sel))))
            return
        e = sel[0]
        if e.dir:
            self.preview_none(leaf(e.path) + "\nFolder · modified " + e.time_text + "\nDouble-click to open it.")
            return
        info = leaf(e.path) + "\n" + size_text(e.size) + " · modified " + e.time_text + "\n" + self.pretty(parent_dir(e.path))
        if e.size > fm.PREVIEW_MAX_BYTES:
            self.preview_none(info + "\nToo big to preview. Double-click to open it.")
            return
        self.preview_none("Loading preview...\n" + info)

        def work():
            self.ui(done, self.fetch(e))

        def done(local):
            if mine != self.preview_gen:
                return
            if local is None:
                self.preview_none("Couldn't read this file from the phone.\n" + info)
                return
            self._render_preview(local, leaf(e.path), e.size, e.time_text, self.pretty(parent_dir(e.path)))

        threading.Thread(target=work, daemon=True).start()

    def fetch(self, e):
        """Copies a phone file to the preview cache (once) and returns the local copy."""
        serial = self.serial()
        if serial is None:
            return None
        os.makedirs(self.preview_dir, mode=0o700, exist_ok=True)
        f = os.path.join(self.preview_dir, fm.thumb_key(e) + "-" + leaf(e.path))
        if fm.local_file_ok(f, e.size):
            return f
        adb.run_wait(fm.HOURS6, "-s", serial, "pull", "-a", e.path, f)
        return f if fm.local_file_ok(f, e.size) else None

    def preview_none(self, text):
        self.preview_stack.set_visible_child_name("image")
        self.preview_image.set_paintable(None)
        self.preview_info.set_label(text)
        self.preview_file = None

    def _render_preview(self, file, name, size, time_text, where):
        ext = os.path.splitext(file)[1].lower()
        extra = ""
        self.preview_image.set_paintable(None)
        self.preview_stack.set_visible_child_name("image")
        try:
            if ext in fm.TEXT_EXT:
                with open(file, encoding="utf-8", errors="replace") as f:
                    self.preview_text.get_buffer().set_text(f.read(100000))
                self.preview_stack.set_visible_child_name("text")
            else:
                pb, w, h = make_image(file, 900)
                if pb is not None:
                    if w and h:
                        extra = " · %d × %d" % (w, h)
                    self.preview_image.set_paintable(texture(pb))
                else:
                    ctype, _unsure = Gio.content_type_guess(file, None)
                    icon = Gio.content_type_get_icon(ctype)
                    theme = Gtk.IconTheme.get_for_display(Gdk.Display.get_default())
                    self.preview_image.set_paintable(theme.lookup_by_gicon(icon, 96, 1, Gtk.TextDirection.NONE, 0))
        except (OSError, GLib.Error):
            pass
        self.preview_info.set_label(name + "\n" + size_text(size) + extra + " · modified " + time_text + "\n" + where)
        self.preview_open.set_visible(True)
        self.preview_file = file

    def open_entry(self):
        """Double-click / Enter: open a folder, or open a file with the laptop's default app."""
        if self.tabs.get_current_page() == 1:
            f = self.preview_file
            if f and os.path.isfile(f):
                err = desktop.open_file(f)
                if err:
                    self.say("No app on this laptop opens that file: " + err)
            return
        sel = self.selected()
        if len(sel) != 1 or self.running:
            return
        e = sel[0]
        if e.dir:
            self.go(e.path)
            return
        self.say("Opening " + leaf(e.path) + "...")

        def work():
            self.ui(done, self.fetch(e))

        def done(local):
            if local is None:
                self.say("Couldn't open that file.")
                return
            err = desktop.open_file(local)
            self.say("No app on this laptop opens that file: " + err if err else
                     "Opened a preview copy of " + leaf(e.path) + ". Use Copy to laptop to keep it.")

        threading.Thread(target=work, daemon=True).start()

    # ---------- phone file operations ----------

    def rename(self):
        sel = self.selected()
        if len(sel) != 1 or self.running:
            return
        e = sel[0]

        def go(name):
            if not name or name == leaf(e.path):
                return
            if "/" in name:
                self.say("A name can't contain /.")
                return
            target = parent_dir(e.path) + "/" + name

            def work(serial):
                if fm.remote_size(serial, target) >= 0 or fm.remote_exists(serial, target):
                    return "There's already something called " + name + " there."
                adb.shell(serial, "mv -n " + q(e.path) + " " + q(target))
                if not fm.remote_exists(serial, target):
                    return "The phone didn't rename it."
                fm.scan(serial, e.path)
                fm.scan(serial, target)
                return "Renamed to " + name + "."

            self.phone_job(work)

        self._prompt("Rename", "New name:", leaf(e.path), go)

    def delete_selected(self):
        sel = self.selected()
        if not sel or self.running:
            return
        what = leaf(sel[0].path) if len(sel) == 1 else "%d items" % len(sel)

        def work(serial):
            gone = 0
            for e in sel:
                adb.shell(serial, ("rm -rf " if e.dir else "rm -f ") + q(e.path))
                if not fm.remote_exists(serial, e.path):
                    gone += 1
                    fm.scan(serial, e.path)
            return "Deleted %d of %d from the phone." % (gone, len(sel))

        self._confirm("Delete " + what + " from the phone?\n\nThis can't be undone from Daelink." +
                      ("\nFolders are deleted with everything inside." if any(x.dir for x in sel) else ""),
                      lambda: self.phone_job(work))

    def new_folder(self):
        if self.results or self.running:
            return

        def go(name):
            if not name.strip() or "/" in name:
                return
            target = self.cwd + "/" + name.strip()

            def work(serial):
                adb.shell(serial, "mkdir -p " + q(target))
                return "Made " + name + "." if "yes" in adb.shell(serial, "[ -d " + q(target) + " ] && echo yes") \
                    else "The phone didn't make the folder."

            self.phone_job(work)

        self._prompt("New folder", "Folder name:", "New folder", go)

    def phone_job(self, work):
        """Runs a quick phone change off the UI thread, then reports and refreshes."""
        directory = self.view

        def run():
            serial = self.serial()
            if serial is None:
                text = "Connect to the phone first."
            else:
                try:
                    text = work(serial)
                except Exception as ex:  # noqa: BLE001
                    text = "Something went wrong: " + str(ex)
            self.ui(done, text)

        def done(text):
            self.say(text)
            self.list_cache.clear()
            if self.view == directory:
                if directory.startswith("*search"):
                    self.deep_search()
                else:
                    self.open_dir(directory, text)

        threading.Thread(target=run, daemon=True).start()

    def stage(self, picked):
        """Gets phone files into a temp folder for drag-out or Ctrl+C. Blocks while it copies."""
        if not picked:
            return None
        if sum(e.size for e in picked) > 500 * 1024 * 1024:
            self.say("That's a lot at once. Tick the files and use Copy to laptop instead.")
            return None
        serial = self.serial()
        if serial is None:
            self.say("Connect to the phone first.")
            return None
        directory = tempfile.mkdtemp(prefix="Daelink-drag-")
        self.state.set_label("Getting %d file%s from the phone..." % (len(picked), plural(len(picked))))
        ctx = GLib.MainContext.default()
        while ctx.pending():
            ctx.iteration(False)
        files = []
        for e in picked:
            f = os.path.join(directory, leaf(e.path))
            adb.run_wait(fm.HOURS6, "-s", serial, "pull", "-a", e.path, f)
            if fm.local_file_ok(f, e.size):
                files.append(f)
        if not files:
            self.say("Couldn't get those files from the phone.")
            return None
        return files

    def _drag_prepare(self, _source, _x, _y):
        if self.running:
            return None
        files = self.stage([e for e in self.selected() if not e.dir])
        if files is None:
            return None
        value = desktop.file_list(files)
        if value is None:
            self.say("Dragging files out needs a newer desktop (GTK 4.8). Use Copy to laptop instead.")
            return None
        self.say("Drop them wherever you want them.")
        return Gdk.ContentProvider.new_for_value(value)

    def copy_to_clipboard(self):
        if self.running:
            return
        files = self.stage([e for e in self.chosen() if not e.dir])
        if files is None:
            return
        if not desktop.copy_files(files):
            self.say("Copying files to the clipboard needs a newer desktop (GTK 4.8). Use Copy to laptop instead.")
            return
        self.say("Copied %d file%s. Paste (Ctrl+V) in any folder, email or chat on the laptop." % (len(files), plural(len(files))))

    # ---------- phone to laptop ----------

    def pull(self):
        items = self.chosen()
        if not items:
            self.say("Tick or select the files you want first.")
            return
        dest = self.save_to.get_text().strip()
        try:
            os.makedirs(dest, exist_ok=True)
        except OSError as ex:
            self.say("Can't save to that folder: " + str(ex))
            return
        move = self.pull_move.get_active()
        open_after = self.open_when_done.get_active()

        def go():
            self.settings.saveTo = dest
            self.settings.save()
            self.start(lambda serial: self._pull_work(serial, items, dest, move, open_after))

        if move:
            self._confirm("Move %d item%s to %s?\n\nEach one is deleted from the phone only after its copy on this laptop "
                          "is checked." % (len(items), plural(len(items)), dest), go)
        else:
            go()

    def _pull_work(self, serial, items, dest, move, open_after):
        for e in items:
            if e.dir:
                e.size = fm.remote_total(serial, e.path)[1]
        total, done = max(1, sum(e.size for e in items)), 0
        ok = failed = skipped = 0
        first = None
        started = time.monotonic()
        for i, e in enumerate(items):
            if self.cancelled:
                break
            target = os.path.join(dest, leaf(e.path))
            remote = fm.remote_total(serial, e.path) if e.dir else None
            already = fm.local_matches(target, remote) if e.dir else fm.local_file_ok(target, e.size)
            if not already:
                target = fm.unique_local(target)
            self.say("%s %d of %d: %s (%s)%s" % ("Moving" if move else "Copying", i + 1, len(items), leaf(e.path),
                                                 size_text(e.size), fm.speed(done, time.monotonic() - started)))
            if not already:
                adb.run_wait(fm.HOURS6, "-s", serial, "pull", "-a", e.path, target)
            good = fm.local_matches(target, remote) if e.dir else fm.local_file_ok(target, e.size)
            if not good:
                failed += 1
                continue
            if already:
                skipped += 1
            else:
                ok += 1
            first = first or target
            if move:
                adb.shell(serial, ("rm -rf " if e.dir else "rm -f ") + q(e.path))
                fm.scan(serial, e.path)
            done += e.size
            self.progress(done, total)
        secs = max(1, int(time.monotonic() - started))
        text = "%s%s %d item%s (%s) to %s in %d s%s%s." % (
            "Stopped. " if self.cancelled else "Done. ", "Moved" if move else "Copied", ok, plural(ok), size_text(done), dest, secs,
            "; %d were already there" % skipped if skipped else "",
            "; %d didn't check out and were left on the phone" % failed if failed else "")
        self.say(text)
        if open_after and first is not None:
            self.ui(desktop.show_in_folder, first)
        if move:
            def reload():
                self.list_cache.clear()
                if self.view.startswith("*search"):
                    self.deep_search()
                else:
                    self.open_dir(self.view, text)
            self.ui(reload)

    # ---------- laptop to phone ----------

    def add_local(self, paths):
        have = {self.local_store.get_item(i).file for i in range(self.local_store.get_n_items())}
        for file, sub, size in fm.expand_local(paths):
            if file not in have:
                have.add(file)
                self.local_store.append(LocalRow(file, sub, size))
        self.tabs.set_current_page(1)
        self.update_send()

    def _remove_local(self):
        bits = self.local_sel.get_selection()
        for pos in sorted((bits.get_nth(i) for i in range(bits.get_size())), reverse=True):
            self.local_store.remove(pos)
        self.update_send()

    def queue(self):
        return [self.local_store.get_item(i) for i in range(self.local_store.get_n_items())]

    def update_send(self):
        qd = self.queue()
        self.push_go.set_sensitive(bool(qd) and not self.running)
        if not self.running:
            self.say("Add files or folders, drop them in, or paste them." if not qd else
                     "%d file%s ready · %s" % (len(qd), plural(len(qd)), size_text(sum(l.size for l in qd))))

    def phone_folder(self, text):
        text = text.strip().strip("/") if not text.strip().startswith("/") else text.strip().rstrip("/")
        if text.lower().startswith("sd card") and self.sd_root is not None:
            return (self.sd_root + text[7:]).rstrip("/")
        if text.startswith("/"):
            return text
        return fm.ROOT + "/Download" if not text else fm.ROOT + "/" + text

    def push(self):
        qd = self.queue()
        if not qd:
            self.say("Add files or folders first.")
            return
        folder = self.phone_folder(self.send_to.get_text())
        move = self.push_move.get_active()

        def go():
            self.settings.sendTo = self.send_to.get_text().strip()
            self.settings.save()
            self.start(lambda serial: self._push_work(serial, qd, folder, move))

        if move:
            self._confirm("Move %d file%s to %s?\n\nEach laptop file goes to the Trash only after its copy on the phone "
                          "is checked." % (len(qd), plural(len(qd)), self.pretty(folder)), go)
        else:
            go()

    def _push_work(self, serial, qd, folder, move):
        total, done = max(1, sum(l.size for l in qd)), 0
        ok = failed = skipped = kept = 0
        sent = []
        started = time.monotonic()
        for i, l in enumerate(qd):
            if self.cancelled:
                break
            directory = folder if not l.sub else folder + "/" + l.sub
            adb.shell(serial, "mkdir -p " + q(directory))
            target = directory + "/" + os.path.basename(l.file)
            already = fm.remote_size(serial, target) == l.size
            if not already:
                target = fm.unique_remote(serial, target)
            self.say("%s %d of %d: %s (%s)%s" % ("Moving" if move else "Sending", i + 1, len(qd), os.path.basename(l.file),
                                                 size_text(l.size), fm.speed(done, time.monotonic() - started)))
            if not already:
                adb.run_wait(fm.HOURS6, "-s", serial, "push", l.file, target)
            if fm.remote_size(serial, target) != l.size:
                failed += 1
                continue
            if already:
                skipped += 1
            else:
                ok += 1
                fm.scan(serial, target)
            if move and not desktop.trash(l.file):
                kept += 1  # e.g. a file on a drive with no Trash; it is never deleted outright
            sent.append(l)
            done += l.size
            self.progress(done, total)
        secs = max(1, int(time.monotonic() - started))

        def clear():
            for pos in range(self.local_store.get_n_items() - 1, -1, -1):
                if self.local_store.get_item(pos) in sent:
                    self.local_store.remove(pos)
            self.list_cache.clear()

        self.ui(clear)
        self.say("%s%s %d file%s (%s) to %s in %d s%s%s." % (
            "Stopped. " if self.cancelled else "Done. ", "Moved" if move else "Sent", ok, plural(ok), size_text(done),
            self.pretty(folder), secs, "; %d were already on the phone" % skipped if skipped else "",
            "; %d didn't check out and stay in the list" % failed if failed else "") +
            (" %d could not go to the Trash, so the laptop cop%s still there." % (kept, "y is" if kept == 1 else "ies are")
             if kept else ""))

    # ---------- shared ----------

    def start(self, work):
        if self.running:
            return
        self.running, self.cancelled = True, False
        self.set_busy(True)
        self.bar.set_fraction(0)

        def run():
            serial = self.serial()
            if serial is None:
                self.say("Connect to the phone first (Connect by cable in the Daelink panel).")
            else:
                try:
                    work(serial)
                except Exception as ex:  # noqa: BLE001
                    self.say("Stopped: " + str(ex))
            self.ui(done)

        def done():
            self.running = False
            self.set_busy(False)
            self.update_pick()
            self.push_go.set_sensitive(self.local_store.get_n_items() > 0)

        threading.Thread(target=run, daemon=True).start()

    def set_busy(self, busy):
        self.cancel.set_sensitive(busy)
        self.set_cursor(Gdk.Cursor.new_from_name("progress", None) if busy else None)
        for w in self.busy_widgets:
            w.set_sensitive(not busy)
        if busy:
            self.pull_go.set_sensitive(False)
            self.push_go.set_sensitive(False)

    def _stop(self, *_a):
        self.cancelled = True
        self.say("Stopping after the current file...")

    def _close_request(self, *_a):
        if not self.running:
            self._destroyed()  # GTK does not always announce the close afterwards, so tidy up here
            return False
        self.cancelled = True
        self.say("Finishing the current file, then you can close this window.")
        return True

    def _destroyed(self, *_a):
        if self.gen < 0:
            return
        self.gen = -1  # stops thumbnail workers and late UI callbacks
        if self.preview_timer:
            GLib.source_remove(self.preview_timer)
            self.preview_timer = 0
        try:
            self.settings.save()
        except OSError:
            pass
        shutil.rmtree(self.preview_dir, ignore_errors=True)
