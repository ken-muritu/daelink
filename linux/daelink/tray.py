"""
Tray icon over D-Bus: StatusNotifierItem + com.canonical.dbusmenu, written against Gio so it needs no
extra library and works with GTK 4. Shown by KDE, XFCE, Cinnamon, MATE, Budgie, LXQt, and by GNOME when the
AppIndicator extension is on (Ubuntu ships it enabled).
"""
from gi.repository import Gio, GLib

SNI_XML = """<node><interface name="org.kde.StatusNotifierItem">
<property name="Category" type="s" access="read"/><property name="Id" type="s" access="read"/>
<property name="Title" type="s" access="read"/><property name="Status" type="s" access="read"/>
<property name="WindowId" type="u" access="read"/><property name="IconName" type="s" access="read"/>
<property name="IconPixmap" type="a(iiay)" access="read"/><property name="OverlayIconName" type="s" access="read"/>
<property name="OverlayIconPixmap" type="a(iiay)" access="read"/>
<property name="AttentionIconName" type="s" access="read"/>
<property name="AttentionIconPixmap" type="a(iiay)" access="read"/>
<property name="AttentionMovieName" type="s" access="read"/>
<property name="IconThemePath" type="s" access="read"/>
<property name="ToolTip" type="(sa(iiay)ss)" access="read"/><property name="ItemIsMenu" type="b" access="read"/>
<property name="Menu" type="o" access="read"/>
<method name="ContextMenu"><arg type="i" direction="in"/><arg type="i" direction="in"/></method>
<method name="Activate"><arg type="i" direction="in"/><arg type="i" direction="in"/></method>
<method name="SecondaryActivate"><arg type="i" direction="in"/><arg type="i" direction="in"/></method>
<method name="Scroll"><arg type="i" direction="in"/><arg type="s" direction="in"/></method>
<signal name="NewTitle"/><signal name="NewIcon"/><signal name="NewAttentionIcon"/><signal name="NewOverlayIcon"/>
<signal name="NewToolTip"/><signal name="NewStatus"><arg type="s"/></signal>
</interface></node>"""

MENU_XML = """<node><interface name="com.canonical.dbusmenu">
<property name="Version" type="u" access="read"/><property name="TextDirection" type="s" access="read"/>
<property name="Status" type="s" access="read"/><property name="IconThemePath" type="as" access="read"/>
<method name="GetLayout"><arg type="i" direction="in"/><arg type="i" direction="in"/><arg type="as" direction="in"/>
<arg type="u" direction="out"/><arg type="(ia{sv}av)" direction="out"/></method>
<method name="GetGroupProperties"><arg type="ai" direction="in"/><arg type="as" direction="in"/>
<arg type="a(ia{sv})" direction="out"/></method>
<method name="GetProperty"><arg type="i" direction="in"/><arg type="s" direction="in"/><arg type="v" direction="out"/></method>
<method name="Event"><arg type="i" direction="in"/><arg type="s" direction="in"/><arg type="v" direction="in"/>
<arg type="u" direction="in"/></method>
<method name="EventGroup"><arg type="a(isvu)" direction="in"/><arg type="ai" direction="out"/></method>
<method name="AboutToShow"><arg type="i" direction="in"/><arg type="b" direction="out"/></method>
<method name="AboutToShowGroup"><arg type="ai" direction="in"/><arg type="ai" direction="out"/><arg type="ai" direction="out"/></method>
<signal name="ItemsPropertiesUpdated"><arg type="a(ia{sv})"/><arg type="a(ias)"/></signal>
<signal name="LayoutUpdated"><arg type="u"/><arg type="i"/></signal>
<signal name="ItemActivationRequested"><arg type="i"/><arg type="u"/></signal>
</interface></node>"""

WATCHER = "org.kde.StatusNotifierWatcher"
ITEM_PATH, MENU_PATH = "/StatusNotifierItem", "/MenuBar"


class Item:
    """One menu row. kind: "" (plain), "separator", "radio"; children makes it a submenu."""
    def __init__(self, label="", action=None, kind="", checked=None, children=None):
        self.label, self.action, self.kind, self.checked, self.children = label, action, kind, checked, children or []
        self.id = 0

    def props(self):
        if self.kind == "separator":
            return {"type": GLib.Variant("s", "separator")}
        p = {"label": GLib.Variant("s", self.label), "enabled": GLib.Variant("b", True), "visible": GLib.Variant("b", True)}
        if self.kind == "radio":
            p["toggle-type"] = GLib.Variant("s", "radio")
            p["toggle-state"] = GLib.Variant("i", 1 if (self.checked() if callable(self.checked) else self.checked) else 0)
        if self.children:
            p["children-display"] = GLib.Variant("s", "submenu")
        return p


class Tray:
    def __init__(self, app_id, title, icon_pixmaps, items, on_activate):
        """icon_pixmaps: [(width, height, ARGB32 big-endian bytes)]; items: [Item]; on_activate: left click."""
        self.title, self.tooltip, self.pixmaps, self.on_activate = title, title, icon_pixmaps, on_activate
        self.app_id = app_id
        self.items = {}
        self.root = Item(children=items)
        self._number(self.root, [0])
        self.revision = 1
        self.available = False
        self.bus = None
        self._ids = []
        self._watch = 0

    def _number(self, item, counter):
        item.id = counter[0]
        self.items[item.id] = item
        for c in item.children:
            counter[0] += 1
            self._number(c, counter)

    def set_items(self, items):
        """Replaces the whole menu, for rows that come and go (saved phones)."""
        self.root, self.items = Item(children=items), {}
        self._number(self.root, [0])
        self.refresh()

    def start(self):
        """Registers with the desktop's tray. Returns True when a tray is there to show the icon."""
        try:
            self.bus = Gio.bus_get_sync(Gio.BusType.SESSION, None)
            sni = Gio.DBusNodeInfo.new_for_xml(SNI_XML).interfaces[0]
            menu = Gio.DBusNodeInfo.new_for_xml(MENU_XML).interfaces[0]
            self._ids.append(self.bus.register_object(ITEM_PATH, sni, self._sni_call, self._sni_get, None))
            self._ids.append(self.bus.register_object(MENU_PATH, menu, self._menu_call, self._menu_get, None))
        except GLib.Error:
            return False
        # Register now and again whenever a tray host (re)appears, e.g. after the shell restarts.
        self._watch = Gio.bus_watch_name_on_connection(self.bus, WATCHER, Gio.BusNameWatcherFlags.NONE,
                                                       lambda *a: self._register(), lambda *a: self._gone())
        return self._register()

    def _gone(self):
        self.available = False

    def _register(self):
        try:
            self.bus.call_sync(WATCHER, "/StatusNotifierWatcher", WATCHER, "RegisterStatusNotifierItem",
                               GLib.Variant("(s)", (self.bus.get_unique_name(),)), None,
                               Gio.DBusCallFlags.NONE, 3000, None)
            self.available = True
        except GLib.Error:
            self.available = False
        return self.available

    def stop(self):
        if self.bus is None:
            return
        if self._watch:
            Gio.bus_unwatch_name(self._watch)
            self._watch = 0
        for i in self._ids:
            self.bus.unregister_object(i)
        self._ids = []
        self.available = False

    def set_tooltip(self, text):
        if text == self.tooltip or self.bus is None:
            return
        self.tooltip = text
        self._emit(ITEM_PATH, "org.kde.StatusNotifierItem", "NewToolTip", None)

    def refresh(self):
        """Call after a radio item's state changes."""
        self.revision += 1
        if self.bus is not None:
            self._emit(MENU_PATH, "com.canonical.dbusmenu", "LayoutUpdated", GLib.Variant("(ui)", (self.revision, 0)))

    def _emit(self, path, iface, name, params):
        try:
            self.bus.emit_signal(None, path, iface, name, params)
        except GLib.Error:
            pass

    # ----- StatusNotifierItem -----

    def _sni_get(self, conn, sender, path, iface, prop):
        empty = GLib.Variant("a(iiay)", [])
        return {
            "Category": GLib.Variant("s", "ApplicationStatus"), "Id": GLib.Variant("s", self.app_id),
            "Title": GLib.Variant("s", self.title), "Status": GLib.Variant("s", "Active"),
            "WindowId": GLib.Variant("u", 0), "IconName": GLib.Variant("s", ""),
            "IconPixmap": GLib.Variant("a(iiay)", self.pixmaps), "OverlayIconName": GLib.Variant("s", ""),
            "OverlayIconPixmap": empty, "AttentionIconName": GLib.Variant("s", ""), "AttentionIconPixmap": empty,
            "AttentionMovieName": GLib.Variant("s", ""), "IconThemePath": GLib.Variant("s", ""),
            "ToolTip": GLib.Variant("(sa(iiay)ss)", ("", [], self.tooltip, "")),
            "ItemIsMenu": GLib.Variant("b", False), "Menu": GLib.Variant("o", MENU_PATH),
        }.get(prop)

    def _sni_call(self, conn, sender, path, iface, method, params, invocation):
        invocation.return_value(None)
        if method == "Activate":
            GLib.idle_add(self._run, self.on_activate)

    @staticmethod
    def _run(fn):
        fn()
        return False

    # ----- dbusmenu -----

    def _menu_get(self, conn, sender, path, iface, prop):
        return {"Version": GLib.Variant("u", 3), "TextDirection": GLib.Variant("s", "ltr"),
                "Status": GLib.Variant("s", "normal"), "IconThemePath": GLib.Variant("as", [])}.get(prop)

    def _layout(self, item, depth):
        kids = []
        if depth != 0:
            kids = [self._layout(c, depth - 1) for c in item.children]
        props = item.props() if item.id else {"children-display": GLib.Variant("s", "submenu")}
        return GLib.Variant("(ia{sv}av)", (item.id, props, kids))

    def _event(self, item_id, event):
        item = self.items.get(item_id)
        if event == "clicked" and item is not None and item.action is not None:
            GLib.idle_add(self._run, item.action)

    def _menu_call(self, conn, sender, path, iface, method, params, invocation):
        a = params.unpack()
        if method == "GetLayout":
            item = self.items.get(a[0])
            if item is None:
                invocation.return_dbus_error("org.freedesktop.DBus.Error.InvalidArgs", "no such menu item")
                return
            invocation.return_value(GLib.Variant.new_tuple(GLib.Variant("u", self.revision), self._layout(item, a[1])))
        elif method == "GetGroupProperties":
            ids = a[0] or sorted(self.items)
            out = [(i, self.items[i].props() if i else {}) for i in ids if i in self.items]
            invocation.return_value(GLib.Variant("(a(ia{sv}))", (out,)))
        elif method == "GetProperty":
            item = self.items.get(a[0])
            value = item.props().get(a[1]) if item is not None and a[0] else None
            if value is None:
                invocation.return_dbus_error("org.freedesktop.DBus.Error.InvalidArgs", "no such property")
            else:
                invocation.return_value(GLib.Variant("(v)", (value,)))
        elif method == "Event":
            invocation.return_value(None)
            self._event(a[0], a[1])
        elif method == "EventGroup":
            invocation.return_value(GLib.Variant("(ai)", ([],)))
            for e in a[0]:
                self._event(e[0], e[1])
        elif method == "AboutToShow":
            invocation.return_value(GLib.Variant("(b)", (False,)))
        elif method == "AboutToShowGroup":
            invocation.return_value(GLib.Variant("(aiai)", ([], [])))
        else:
            invocation.return_dbus_error("org.freedesktop.DBus.Error.UnknownMethod", method)
