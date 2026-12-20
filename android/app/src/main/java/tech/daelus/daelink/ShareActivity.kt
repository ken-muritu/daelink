package tech.daelus.daelink

import android.app.Activity
import android.content.Context
import android.graphics.Bitmap
import android.graphics.BitmapFactory
import android.graphics.Canvas
import android.graphics.Color
import android.graphics.RectF
import android.os.Bundle
import android.os.Handler
import android.os.Looper
import android.text.InputType
import android.view.Gravity
import android.view.KeyEvent
import android.view.MotionEvent
import android.view.View
import android.view.ViewConfiguration
import android.view.WindowManager
import android.view.inputmethod.BaseInputConnection
import android.view.inputmethod.EditorInfo
import android.view.inputmethod.InputConnection
import android.view.inputmethod.InputMethodManager
import android.widget.Button
import android.widget.LinearLayout
import android.widget.TextView
import java.io.DataInputStream
import java.net.InetSocketAddress
import java.net.Socket
import java.util.concurrent.Executors
import kotlin.math.abs
import kotlin.math.hypot

/** A computer's own screen, shared by Daelink on Windows: both sets of keyboards and mice keep working. */
class ShareActivity : Activity() {
    private val net = Executors.newSingleThreadExecutor()
    @Volatile private var socket: Socket? = null
    @Volatile private var session: Any? = null   // set while on screen; a new one ends the old connection loop
    private lateinit var screen: ScreenView
    private lateinit var status: TextView
    private var ctrl = false

    fun send(line: String) {
        if (net.isShutdown) return
        net.execute { runCatching { socket?.getOutputStream()?.write((line + "\n").toByteArray()) } }
    }

    fun type(text: CharSequence) {
        for (ch in text) {
            if (ch == '\n') send("K 13")
            else if (ctrl && ch.uppercaseChar() in 'A'..'Z') { send("H 17 1"); send("K ${ch.uppercaseChar().code}"); send("H 17 0"); ctrl = false }
            else send("T ${ch.code}")
        }
    }

    override fun onCreate(state: Bundle?) {
        super.onCreate(state)
        window.addFlags(WindowManager.LayoutParams.FLAG_KEEP_SCREEN_ON)
        screen = ScreenView(this)
        status = TextView(this).apply { setTextColor(Color.parseColor("#D9A54C")); setPadding(24, 8, 24, 8); text = "Connecting..." }
        val bar = LinearLayout(this)
        fun key(label: String, action: () -> Unit) = bar.addView(Button(this).apply {
            text = label; isAllCaps = false; minWidth = 0; minimumWidth = 0; isFocusable = false; setOnClickListener { action() }
        }, LinearLayout.LayoutParams(0, LinearLayout.LayoutParams.WRAP_CONTENT, 1f))
        key("\u2328") {
            screen.requestFocus()
            (getSystemService(Context.INPUT_METHOD_SERVICE) as InputMethodManager).toggleSoftInput(InputMethodManager.SHOW_FORCED, 0)
        }
        key("Esc") { send("K 27") }
        key("Tab") { send("K 9") }
        key("Ctrl") { ctrl = !ctrl; status.text = if (ctrl) "Ctrl: type a letter" else "" }
        key("Win") { send("K 91") }
        key("Fit") { screen.fit() }
        setContentView(LinearLayout(this).apply {
            orientation = LinearLayout.VERTICAL; setBackgroundColor(Color.BLACK)
            addView(status, LinearLayout.LayoutParams(-1, -2))
            addView(screen, LinearLayout.LayoutParams(-1, 0, 1f))
            addView(bar.apply { gravity = Gravity.CENTER }, LinearLayout.LayoutParams(-1, -2))
        })
    }

    override fun onStart() {
        super.onStart()
        val host = intent.getStringExtra("host") ?: return finish()
        val port = intent.getIntExtra("port", 0)
        val key = intent.getStringExtra("key") ?: return finish()
        val name = intent.getStringExtra("name") ?: host
        val mine = Any()
        session = mine
        Thread {
            while (session === mine) {
                var frames = 0
                val s = Socket()
                try {
                    s.connect(InetSocketAddress(host, port), 6000)
                    s.tcpNoDelay = true
                    s.soTimeout = 15000   // a still screen sends something every 5 seconds: silence means it is gone
                    s.getOutputStream().write("DL2 $key\n".toByteArray())
                    if (session !== mine) return@Thread
                    socket = s
                    val input = DataInputStream(s.getInputStream().buffered(1 shl 16))
                    while (session === mine) {
                        val w = input.readInt(); val h = input.readInt(); val count = input.readInt()
                        require(w in 1..10_000 && h in 1..10_000 && count in 0..20_000)
                        val tiles = List(count) {
                            val x = input.readInt(); val y = input.readInt(); val n = input.readInt()
                            require(n in 1..8_000_000)
                            val data = ByteArray(n); input.readFully(data)
                            Triple(x, y, BitmapFactory.decodeByteArray(data, 0, n) ?: error("bad tile"))
                        }
                        frames++
                        runOnUiThread {
                            if (count > 0) { screen.paint(w, h, tiles); if (!ctrl) status.text = "" }
                            else status.text = "$name is locked or its screen is elsewhere. Use Remote Desktop to get in."
                            send("A")
                        }
                    }
                } catch (e: Exception) {
                    runOnUiThread {
                        if (session === mine) status.text = if (frames > 0) "The connection to $name dropped. Trying again..."
                            else "$name is not answering. Is screen sharing on there? Trying again..."
                    }
                } finally { runCatching { s.close() } }
                if (session === mine) Thread.sleep(2000)
            }
        }.start()
    }

    override fun onStop() {
        super.onStop()
        session = null
        runCatching { socket?.close() }
        socket = null
    }

    override fun onDestroy() { super.onDestroy(); net.shutdown() }
}

/** Touch: tap clicks, long press right-clicks, drag drags; two fingers scroll, pinch zooms (then they pan). */
class ScreenView(private val host: ShareActivity) : View(host) {
    private var image: Bitmap? = null
    private var zoom = 1f
    private var panX = 0f
    private var panY = 0f
    private val box = RectF()
    private val slop = ViewConfiguration.get(host).scaledTouchSlop
    private val clock = Handler(Looper.getMainLooper())
    private var downX = 0f
    private var downY = 0f
    private var dragging = false
    private var spent = false
    private var lastX = 0f
    private var lastY = 0f
    private var lastSpan = 0f
    private var startSpan = 0f
    private var pinching = false
    private var wheel = 0f
    private val longPress = Runnable { if (!dragging && !spent) { spent = true; move(downX, downY); host.send("D 2"); host.send("U 2"); performHapticFeedback(0) } }

    init { isFocusable = true; isFocusableInTouchMode = true }

    /** Draws the parts that changed onto the picture kept from earlier frames. */
    fun paint(w: Int, h: Int, tiles: List<Triple<Int, Int, Bitmap>>) {
        val kept = image?.takeIf { it.width == w && it.height == h } ?: Bitmap.createBitmap(w, h, Bitmap.Config.ARGB_8888).also { image = it }
        val canvas = Canvas(kept)
        for ((x, y, tile) in tiles) { canvas.drawBitmap(tile, x.toFloat(), y.toFloat(), null); tile.recycle() }
        invalidate()
    }
    fun fit() { zoom = 1f; panX = 0f; panY = 0f; invalidate() }

    private fun place() {
        val b = image ?: return
        val scale = minOf(width.toFloat() / b.width, height.toFloat() / b.height) * zoom
        val w = b.width * scale; val h = b.height * scale
        panX = panX.coerceIn(-maxOf(0f, (w - width) / 2), maxOf(0f, (w - width) / 2))
        panY = panY.coerceIn(-maxOf(0f, (h - height) / 2), maxOf(0f, (h - height) / 2))
        box.set((width - w) / 2 + panX, (height - h) / 2 + panY, (width + w) / 2 + panX, (height + h) / 2 + panY)
    }

    override fun onDraw(c: Canvas) { place(); image?.let { c.drawBitmap(it, null, box, null) } }

    private fun move(x: Float, y: Float) {
        if (box.width() <= 0) return
        val nx = ((x - box.left) / box.width()).coerceIn(0f, 1f)
        val ny = ((y - box.top) / box.height()).coerceIn(0f, 1f)
        host.send("M ${(nx * 65535).toInt()} ${(ny * 65535).toInt()}")
    }

    override fun onTouchEvent(e: MotionEvent): Boolean {
        place()
        when (e.actionMasked) {
            MotionEvent.ACTION_DOWN -> {
                downX = e.x; downY = e.y; dragging = false; spent = false
                clock.postDelayed(longPress, ViewConfiguration.getLongPressTimeout().toLong())
            }
            MotionEvent.ACTION_POINTER_DOWN -> {
                clock.removeCallbacks(longPress)
                if (dragging) { host.send("U 1"); dragging = false }
                spent = true; pinching = false; wheel = 0f
                lastX = (e.getX(0) + e.getX(1)) / 2; lastY = (e.getY(0) + e.getY(1)) / 2
                lastSpan = hypot(e.getX(0) - e.getX(1), e.getY(0) - e.getY(1)); startSpan = lastSpan
                move(lastX, lastY)
            }
            MotionEvent.ACTION_MOVE -> if (e.pointerCount >= 2) {
                val x = (e.getX(0) + e.getX(1)) / 2; val y = (e.getY(0) + e.getY(1)) / 2
                val span = hypot(e.getX(0) - e.getX(1), e.getY(0) - e.getY(1))
                if (abs(span - startSpan) > slop * 3) pinching = true
                if (pinching && lastSpan > 0) zoom = (zoom * span / lastSpan).coerceIn(1f, 5f)
                if (pinching || zoom > 1.01f) { panX += x - lastX; panY += y - lastY; invalidate() }
                else {
                    wheel += (y - lastY) * 4
                    if (abs(wheel) >= 40) { host.send("S ${wheel.toInt()}"); wheel = 0f }
                }
                lastX = x; lastY = y; lastSpan = span
            } else if (!spent) {
                if (!dragging && hypot(e.x - downX, e.y - downY) > slop) {
                    clock.removeCallbacks(longPress); dragging = true; move(downX, downY); host.send("D 1")
                }
                if (dragging) move(e.x, e.y)
            }
            MotionEvent.ACTION_UP -> {
                clock.removeCallbacks(longPress)
                if (dragging) { move(e.x, e.y); host.send("U 1") }
                else if (!spent) { move(downX, downY); host.send("D 1"); host.send("U 1") }
            }
            MotionEvent.ACTION_CANCEL -> { clock.removeCallbacks(longPress); if (dragging) host.send("U 1") }
        }
        return true
    }

    override fun onCheckIsTextEditor() = true

    override fun onCreateInputConnection(out: EditorInfo): InputConnection {
        // A password-style field stops the phone keyboard from holding words back to correct them.
        out.inputType = InputType.TYPE_CLASS_TEXT or InputType.TYPE_TEXT_VARIATION_VISIBLE_PASSWORD
        out.imeOptions = EditorInfo.IME_FLAG_NO_EXTRACT_UI or EditorInfo.IME_FLAG_NO_FULLSCREEN
        return object : BaseInputConnection(this, false) {
            override fun commitText(text: CharSequence, newCursorPosition: Int): Boolean { host.type(text); return true }
            override fun deleteSurroundingText(before: Int, after: Int): Boolean { repeat(before.coerceIn(0, 50)) { host.send("K 8") }; return true }
        }
    }

    override fun onKeyDown(code: Int, e: KeyEvent): Boolean {
        val vk = when (code) {
            KeyEvent.KEYCODE_DEL -> 8; KeyEvent.KEYCODE_ENTER -> 13; KeyEvent.KEYCODE_TAB -> 9
            KeyEvent.KEYCODE_DPAD_LEFT -> 37; KeyEvent.KEYCODE_DPAD_UP -> 38
            KeyEvent.KEYCODE_DPAD_RIGHT -> 39; KeyEvent.KEYCODE_DPAD_DOWN -> 40
            else -> 0
        }
        if (vk != 0) { host.send("K $vk"); return true }
        if (e.unicodeChar != 0) { host.type(e.unicodeChar.toChar().toString()); return true }
        return super.onKeyDown(code, e)
    }
}
