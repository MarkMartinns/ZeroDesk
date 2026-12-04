package com.zerodesk.app

import android.content.ClipData
import android.content.ClipboardManager
import android.content.Context
import android.content.Intent
import android.content.pm.ActivityInfo
import android.content.res.Configuration
import android.graphics.Color
import android.graphics.Rect
import android.graphics.SurfaceTexture
import android.os.Build
import android.os.Bundle
import android.os.Handler
import android.os.Looper
import android.text.Editable
import android.text.TextWatcher
import android.view.Gravity
import android.view.KeyEvent
import android.view.Surface
import android.view.TextureView
import android.view.View
import android.view.ViewGroup
import android.view.ViewTreeObserver
import android.view.WindowInsets
import android.view.WindowInsetsController
import android.view.WindowManager
import android.view.inputmethod.InputMethodManager
import android.widget.Button
import android.widget.EditText
import android.widget.FrameLayout
import android.widget.HorizontalScrollView
import android.widget.LinearLayout
import android.widget.ProgressBar
import android.widget.TextView
import android.widget.Toast
import androidx.appcompat.app.AppCompatActivity
import androidx.core.view.ViewCompat
import androidx.core.view.WindowCompat
import androidx.core.view.WindowInsetsCompat
import androidx.core.view.WindowInsetsControllerCompat

class RemoteActivity : AppCompatActivity(), TextureView.SurfaceTextureListener, ClientCallbacks {

    private lateinit var host: SavedHost
    private lateinit var store: HostStore
    private lateinit var appPrefs: AppPrefs

    private lateinit var rootRemote: FrameLayout
    private lateinit var surfaceVideo: TextureView
    private var videoSurface: Surface? = null
    private lateinit var touchOverlay: View
    private lateinit var hiddenInput: EditText
    private lateinit var hudContainer: FlowWrapLayout
    private lateinit var btnHudCollapse: TextView
    private lateinit var txtHudTelemetry: TextView
    private lateinit var btnMode: TextView
    private lateinit var btnAudio: TextView
    private lateinit var btnQuality: TextView
    private lateinit var shortcutsBar: HorizontalScrollView
    private lateinit var shortcutsRow: LinearLayout
    private lateinit var connectingOverlay: LinearLayout
    private lateinit var progressConnect: ProgressBar
    private lateinit var txtConnectStatus: TextView

    private lateinit var touchController: TouchController
    private var decoder: VideoDecoder? = null
    private var audioPlayer: AudioPlayer? = null
    private var client: ZeroDeskClient? = null

    private val uiHandler = Handler(Looper.getMainLooper())
    private var surfaceReady = false
    private var encWidth = 1366
    private var encHeight = 768
    private var activeTransport = ""
    private var lastRttMs = 0L
    private var fpsCounter = 0
    private var lastFpsValue = 0
    private var qualityPreset = 0 // 0=60fps Ultra, 1=720p 60fps, 2=540p 30fps
    private var audioEnabled = true
    private var hudExpanded = true
    private var ignoreTextChange = false

    // Bidirectional clipboard sync state (Android <-> Windows / Android)
    private lateinit var clipboardManager: ClipboardManager
    private var lastSyncedClipboard = ""
    private var isConnectedToHost = false
    private val clipboardListener = ClipboardManager.OnPrimaryClipChangedListener {
        pushLocalClipboardIfChanged()
    }

    // Live keyboard & inset tracking so IME never covers the mouse cursor
    private var currentImeBottomPx = 0
    private var lastTopSafeInsetPx = 0
    private val visibleRect = Rect()
    private var globalLayoutListener: ViewTreeObserver.OnGlobalLayoutListener? = null

    // Sticky modifier state (Ctrl, Alt, Shift, Win)
    private val activeModifiers = mutableMapOf<Int, Boolean>()
    private val modifierViews = mutableMapOf<Int, TextView>()

    private val fpsTicker = object : Runnable {
        override fun run() {
            lastFpsValue = fpsCounter
            fpsCounter = 0
            updateTelemetryLabel()
            uiHandler.postDelayed(this, 1000)
        }
    }

    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        // Explicitly allow system screenshots (never set FLAG_SECURE)
        window.clearFlags(WindowManager.LayoutParams.FLAG_SECURE)
        WindowCompat.setDecorFitsSystemWindows(window, false)
        setContentView(R.layout.activity_remote)
        enterImmersiveMode()

        store = HostStore(this)
        appPrefs = AppPrefs(this)
        clipboardManager = getSystemService(Context.CLIPBOARD_SERVICE) as ClipboardManager
        clipboardManager.addPrimaryClipChangedListener(clipboardListener)
        qualityPreset = appPrefs.defaultQuality
        host = SavedHost(
            hostId = intent.getStringExtra("hostId") ?: "",
            name = intent.getStringExtra("name") ?: "Notebook",
            pin = intent.getStringExtra("pin") ?: "",
            lastLanIp = intent.getStringExtra("lanIp") ?: "",
            tcpPort = intent.getIntExtra("tcpPort", 59000),
            udpPort = intent.getIntExtra("udpPort", 59001)
        )

        rootRemote = findViewById(R.id.rootRemote)
        surfaceVideo = findViewById(R.id.surfaceVideo)
        touchOverlay = findViewById(R.id.touchOverlay)
        hiddenInput = findViewById(R.id.hiddenKeyboardInput)
        hudContainer = findViewById(R.id.hudContainer)
        btnHudCollapse = findViewById(R.id.btnHudCollapse)
        txtHudTelemetry = findViewById(R.id.txtHudTelemetry)
        btnMode = findViewById(R.id.btnMode)
        btnAudio = findViewById(R.id.btnAudio)
        btnQuality = findViewById(R.id.btnQuality)
        shortcutsBar = findViewById(R.id.shortcutsBar)
        shortcutsRow = findViewById(R.id.shortcutsRow)
        connectingOverlay = findViewById(R.id.connectingOverlay)
        progressConnect = findViewById(R.id.progressConnect)
        txtConnectStatus = findViewById(R.id.txtConnectStatus)

        touchController = TouchController(surfaceVideo) { payload, reliable ->
            client?.sendInput(payload, reliable)
        }
        applyPrefsToTouchController()
        touchOverlay.setOnTouchListener { v, ev -> touchController.onTouch(v, ev) }

        setupWindowInsetsAndLayoutListeners()
        setupHudControls()
        setupShortcutsBar()
        setupKeyboardCapture()

        decoder = VideoDecoder(
            onVideoSizeChanged = { w, h ->
                runOnUiThread { adjustSurfaceAspect(w, h) }
            },
            onFrameRendered = {
                fpsCounter++
            }
        )
        audioPlayer = AudioPlayer()
        surfaceVideo.surfaceTextureListener = this
        if (surfaceVideo.isAvailable) {
            surfaceVideo.surfaceTexture?.let { onSurfaceTextureAvailable(it, surfaceVideo.width, surfaceVideo.height) }
        }

        findViewById<Button>(R.id.btnCancelConnect).setOnClickListener { finish() }

        client = ZeroDeskClient(host, this)
        client?.start()
        uiHandler.postDelayed(fpsTicker, 1000)
    }

    private fun setupWindowInsetsAndLayoutListeners() {
        ViewCompat.setOnApplyWindowInsetsListener(rootRemote) { _, insets ->
            val imeInsets = insets.getInsets(WindowInsetsCompat.Type.ime())
            val cutoutTop = insets.getInsets(WindowInsetsCompat.Type.displayCutout()).top
            val statusTop = insets.getInsets(WindowInsetsCompat.Type.statusBars()).top
            val topSafe = maxOf(cutoutTop, statusTop)
            if (topSafe != lastTopSafeInsetPx) {
                lastTopSafeInsetPx = topSafe
                val lp = hudContainer.layoutParams as FrameLayout.LayoutParams
                val baseTop = (8f * resources.displayMetrics.density).toInt()
                lp.topMargin = baseTop + topSafe
                hudContainer.layoutParams = lp
            }

            val imeH = if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.R) {
                imeInsets.bottom
            } else {
                if (imeInsets.bottom > 0) imeInsets.bottom else computeFallbackImeHeight()
            }
            applyImeHeight(imeH)
            insets
        }

        // Reliable IME fallback for older Android 7-10 devices & OEM keyboards
        val listener = ViewTreeObserver.OnGlobalLayoutListener {
            if (Build.VERSION.SDK_INT < Build.VERSION_CODES.R) {
                val fallbackIme = computeFallbackImeHeight()
                if (fallbackIme != currentImeBottomPx) {
                    applyImeHeight(fallbackIme)
                }
            }
        }
        globalLayoutListener = listener
        rootRemote.viewTreeObserver.addOnGlobalLayoutListener(listener)

        rootRemote.addOnLayoutChangeListener { _, l, t, r, b, ol, ot, or, ob ->
            if ((r - l) != (or - ol) || (b - t) != (ob - ot)) {
                adjustSurfaceAspect(encWidth, encHeight)
            }
        }

        surfaceVideo.addOnLayoutChangeListener { _, l, t, r, b, ol, ot, or, ob ->
            if (l != ol || t != ot || r != or || b != ob) {
                syncTouchViewport()
            }
        }

        hudContainer.addOnLayoutChangeListener { _, l, t, r, b, ol, ot, or, ob ->
            if (b != ob || t != ot) {
                syncTouchViewport()
            }
        }

        shortcutsBar.addOnLayoutChangeListener { _, l, t, r, b, ol, ot, or, ob ->
            if (b != ob || t != ot) {
                syncTouchViewport()
            }
        }
    }

    private fun computeFallbackImeHeight(): Int {
        val decor = window.decorView
        val totalH = decor.height
        if (totalH <= 0) return 0
        decor.getWindowVisibleDisplayFrame(visibleRect)
        val diff = totalH - visibleRect.bottom
        return if (diff > totalH / 5) diff else 0
    }

    private fun applyImeHeight(imeH: Int) {
        val safeIme = imeH.coerceAtLeast(0)
        if (safeIme != currentImeBottomPx) {
            currentImeBottomPx = safeIme
            shortcutsBar.translationY = -currentImeBottomPx.toFloat()
            if (safeIme == 0) {
                hiddenInput.clearFocus()
            }
            syncTouchViewport()
        }
    }

    private fun syncTouchViewport() {
        val pw = rootRemote.width
        val ph = rootRemote.height
        if (pw <= 0 || ph <= 0) return

        val hudBottom = if (hudContainer.visibility == View.VISIBLE) hudContainer.bottom else 0
        val shortcutsExtra = if (shortcutsBar.visibility == View.VISIBLE) shortcutsBar.height else 0
        val keyboardInset = if (currentImeBottomPx > 0) currentImeBottomPx + shortcutsExtra else 0

        touchController.updateViewport(pw, ph, hudBottom, keyboardInset)
    }

    private fun enterImmersiveMode() {
        if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.R) {
            window.setDecorFitsSystemWindows(false)
            window.insetsController?.let {
                it.hide(WindowInsets.Type.statusBars() or WindowInsets.Type.navigationBars())
                it.systemBarsBehavior = WindowInsetsController.BEHAVIOR_SHOW_TRANSIENT_BARS_BY_SWIPE
            }
        } else {
            @Suppress("DEPRECATION")
            window.decorView.systemUiVisibility = (
                View.SYSTEM_UI_FLAG_FULLSCREEN or
                    View.SYSTEM_UI_FLAG_HIDE_NAVIGATION or
                    View.SYSTEM_UI_FLAG_IMMERSIVE_STICKY
                )
        }
    }

    private fun setupHudControls() {
        btnHudCollapse.setOnClickListener {
            hudExpanded = !hudExpanded
            for (i in 0 until hudContainer.childCount) {
                val child = hudContainer.getChildAt(i)
                if (child !== btnHudCollapse) {
                    child.visibility = if (hudExpanded) View.VISIBLE else View.GONE
                }
            }
            hudContainer.post { syncTouchViewport() }
        }

        btnMode.setOnClickListener {
            if (touchController.mode == TouchController.Mode.TRACKPAD) {
                touchController.mode = TouchController.Mode.DIRECT
                btnMode.text = "👆 Toque"
                btnMode.isSelected = true
                btnMode.setTextColor(Color.parseColor("#071318"))
                Toast.makeText(this, "Modo Toque Direto ativado", Toast.LENGTH_SHORT).show()
            } else {
                touchController.mode = TouchController.Mode.TRACKPAD
                btnMode.text = "🖱️ Mouse"
                btnMode.isSelected = false
                btnMode.setTextColor(Color.parseColor("#F1F5F9"))
                Toast.makeText(this, "Modo Mouse / Trackpad ativado", Toast.LENGTH_SHORT).show()
            }
        }

        findViewById<TextView>(R.id.btnRotate).setOnClickListener {
            val isLandscape = resources.configuration.orientation == Configuration.ORIENTATION_LANDSCAPE
            requestedOrientation = if (isLandscape) {
                ActivityInfo.SCREEN_ORIENTATION_SENSOR_PORTRAIT
            } else {
                ActivityInfo.SCREEN_ORIENTATION_SENSOR_LANDSCAPE
            }
        }

        findViewById<TextView>(R.id.btnKeyboard).setOnClickListener {
            toggleSoftKeyboard()
        }

        findViewById<TextView>(R.id.btnShortcuts).setOnClickListener { v ->
            val show = shortcutsBar.visibility != View.VISIBLE
            shortcutsBar.visibility = if (show) View.VISIBLE else View.GONE
            shortcutsBar.translationY = -currentImeBottomPx.toFloat()
            v.isSelected = show
            (v as TextView).setTextColor(if (show) Color.parseColor("#071318") else Color.parseColor("#F1F5F9"))
            shortcutsBar.post { syncTouchViewport() }
        }

        btnAudio.setOnClickListener {
            audioEnabled = !audioEnabled
            audioPlayer?.muted = !audioEnabled
            client?.sendAudioToggle(audioEnabled)
            btnAudio.text = if (audioEnabled) "🔊 Som" else "🔇 Mudo"
        }

        btnQuality.setOnClickListener {
            qualityPreset = (qualityPreset + 1) % 3
            client?.sendQualityPreset(qualityPreset)
            btnQuality.text = when (qualityPreset) {
                0 -> "⚡ 60fps"
                1 -> "📺 720p"
                else -> "📶 4G"
            }
        }

        findViewById<TextView>(R.id.btnResetZoom).setOnClickListener {
            touchController.resetZoom()
        }

        findViewById<TextView>(R.id.btnRemoteSettings).setOnClickListener {
            startActivity(Intent(this, SettingsActivity::class.java))
        }

        findViewById<TextView>(R.id.btnDisconnect).setOnClickListener {
            finish()
        }
    }

    private fun applyPrefsToTouchController() {
        touchController.trackpadSensitivity = appPrefs.trackpadSensitivity
        touchController.scrollSensitivity = appPrefs.scrollSensitivity
        touchController.zoomFollowsCursor = appPrefs.zoomFollowsCursor
        touchController.updateTransformForCursor()
    }

    override fun onResume() {
        super.onResume()
        applyPrefsToTouchController()
        enterImmersiveMode()
    }

    override fun onWindowFocusChanged(hasFocus: Boolean) {
        super.onWindowFocusChanged(hasFocus)
        if (hasFocus) {
            enterImmersiveMode()
            // Android 10+ allows reading clipboard once Activity regains window focus
            // (e.g. after copying text in WhatsApp/Chrome and switching back to ZeroDesk!)
            uiHandler.postDelayed({ pushLocalClipboardIfChanged() }, 120)
        }
    }

    private fun pushLocalClipboardIfChanged() {
        if (!isConnectedToHost) return
        try {
            val clip = clipboardManager.primaryClip ?: return
            if (clip.itemCount <= 0) return
            val txt = clip.getItemAt(0)?.coerceToText(this)?.toString() ?: return
            if (txt.isNotEmpty() && txt != lastSyncedClipboard) {
                lastSyncedClipboard = txt
                client?.sendClipboard(txt)
            }
        } catch (_: Exception) {}
    }

    private fun setupShortcutsBar() {
        val density = resources.displayMetrics.density
        fun addBtn(label: String, isStickyMod: Boolean = false, modVk: Int = 0, onClick: () -> Unit) {
            val tv = TextView(this).apply {
                text = label
                setTextColor(Color.parseColor("#F1F5F9"))
                textSize = 12f
                setBackgroundResource(R.drawable.bg_hud_chip)
                val padH = (11 * density).toInt()
                val padV = (7 * density).toInt()
                setPadding(padH, padV, padH, padV)
                val lp = LinearLayout.LayoutParams(
                    ViewGroup.LayoutParams.WRAP_CONTENT,
                    ViewGroup.LayoutParams.WRAP_CONTENT
                )
                lp.marginEnd = (6 * density).toInt()
                layoutParams = lp
                setOnClickListener { onClick() }
            }
            if (isStickyMod) {
                modifierViews[modVk] = tv
                activeModifiers[modVk] = false
            }
            shortcutsRow.addView(tv)
        }

        fun toggleMod(vk: Int) {
            val next = !(activeModifiers[vk] ?: false)
            activeModifiers[vk] = next
            modifierViews[vk]?.let { tv ->
                tv.isSelected = next
                tv.setTextColor(if (next) Color.parseColor("#071318") else Color.parseColor("#F1F5F9"))
            }
            client?.sendInput(Protocol.keyVk(vk, next), true)
        }

        fun tapVk(vk: Int, ext: Boolean = false) {
            client?.sendInput(Protocol.keyVk(vk, true, ext), true)
            uiHandler.postDelayed({
                client?.sendInput(Protocol.keyVk(vk, false, ext), true)
                releaseAllStickyModifiers()
            }, 35)
        }

        // Android Reverse-Control Nav keys (for Android -> Android control!)
        addBtn("◀ Voltar") { client?.sendInput(Protocol.androidNav(0), true) }
        addBtn("● Início") { client?.sendInput(Protocol.androidNav(1), true) }
        addBtn("▢ Recentes") { client?.sendInput(Protocol.androidNav(2), true) }

        // Sticky modifiers
        addBtn("Ctrl", true, 0x11) { toggleMod(0x11) }
        addBtn("Alt", true, 0x12) { toggleMod(0x12) }
        addBtn("Shift", true, 0x10) { toggleMod(0x10) }
        addBtn("Win", true, 0x5B) { toggleMod(0x5B) }

        // Instant combos & common keys
        addBtn("📸 Print") { tapVk(0x2C, true) }
        addBtn("Esc") { tapVk(0x1B) }
        addBtn("Tab") { tapVk(0x09) }
        addBtn("Alt+Tab") { client?.sendInput(Protocol.keyCombo(0x12, 0x09), true) }
        addBtn("Win") { tapVk(0x5B, true) }
        addBtn("Ctrl+C") { client?.sendInput(Protocol.keyCombo(0x11, 0x43), true) }
        addBtn("Ctrl+V") { client?.sendInput(Protocol.keyCombo(0x11, 0x56), true) }
        addBtn("Ctrl+Z") { client?.sendInput(Protocol.keyCombo(0x11, 0x5A), true) }
        addBtn("Ctrl+A") { client?.sendInput(Protocol.keyCombo(0x11, 0x41), true) }
        addBtn("Alt+F4") { client?.sendInput(Protocol.keyCombo(0x12, 0x73), true) }
        addBtn("Del") { tapVk(0x2E, true) }
        addBtn("←") { tapVk(0x25, true) }
        addBtn("↑") { tapVk(0x26, true) }
        addBtn("↓") { tapVk(0x28, true) }
        addBtn("→") { tapVk(0x27, true) }
        addBtn("Home") { tapVk(0x24, true) }
        addBtn("End") { tapVk(0x23, true) }
        addBtn("PgUp") { tapVk(0x21, true) }
        addBtn("PgDn") { tapVk(0x22, true) }
        for (f in 1..12) {
            val vk = 0x70 + (f - 1)
            addBtn("F$f") { tapVk(vk) }
        }
    }

    private fun releaseAllStickyModifiers() {
        for ((vk, active) in activeModifiers) {
            if (active) {
                activeModifiers[vk] = false
                modifierViews[vk]?.let { tv ->
                    tv.isSelected = false
                    tv.setTextColor(Color.parseColor("#F1F5F9"))
                }
                client?.sendInput(Protocol.keyVk(vk, false), true)
            }
        }
    }

    private fun setupKeyboardCapture() {
        // Keep a sentinel space so Backspace always triggers deletion cleanly on all Android IMEs
        ignoreTextChange = true
        hiddenInput.setText(" ")
        hiddenInput.setSelection(1)
        ignoreTextChange = false

        hiddenInput.setOnEditorActionListener { _, _, _ ->
            sendTapVk(0x0D) // VK_RETURN
            true
        }

        hiddenInput.setOnKeyListener { _, keyCode, event ->
            if (event.action == KeyEvent.ACTION_DOWN) {
                when (keyCode) {
                    KeyEvent.KEYCODE_DEL -> {
                        sendTapVk(0x08) // VK_BACK
                        return@setOnKeyListener true
                    }
                    KeyEvent.KEYCODE_ENTER -> {
                        sendTapVk(0x0D) // VK_RETURN
                        return@setOnKeyListener true
                    }
                }
            }
            false
        }

        hiddenInput.addTextChangedListener(object : TextWatcher {
            override fun beforeTextChanged(s: CharSequence?, start: Int, count: Int, after: Int) {}
            override fun onTextChanged(s: CharSequence?, start: Int, before: Int, count: Int) {}
            override fun afterTextChanged(s: Editable?) {
                if (ignoreTextChange) return
                val cur = s?.toString() ?: ""
                if (cur.isEmpty()) {
                    sendTapVk(0x08)
                } else {
                    val typed = if (cur.startsWith(" ")) cur.substring(1) else cur
                    if (typed.isNotEmpty()) {
                        val hasMod = activeModifiers.values.any { it }
                        if (hasMod && typed.length == 1 && typed[0].isLetterOrDigit()) {
                            val vk = typed[0].uppercaseChar().code
                            sendTapVk(vk)
                            releaseAllStickyModifiers()
                        } else {
                            client?.sendInput(Protocol.keyUnicode(typed), true)
                        }
                    }
                }
                ignoreTextChange = true
                hiddenInput.setText(" ")
                hiddenInput.setSelection(1)
                ignoreTextChange = false
            }
        })
    }

    private fun sendTapVk(vk: Int) {
        client?.sendInput(Protocol.keyVk(vk, true), true)
        uiHandler.postDelayed({ client?.sendInput(Protocol.keyVk(vk, false), true) }, 25)
    }

    override fun onConfigurationChanged(newConfig: Configuration) {
        super.onConfigurationChanged(newConfig)
        enterImmersiveMode()
        touchController.resetZoom()
        rootRemote.post {
            adjustSurfaceAspect(encWidth, encHeight)
            syncTouchViewport()
        }
    }

    private fun toggleSoftKeyboard() {
        val imeVisible = currentImeBottomPx > 0 ||
            ViewCompat.getRootWindowInsets(rootRemote)?.isVisible(WindowInsetsCompat.Type.ime()) == true
        val imm = getSystemService(Context.INPUT_METHOD_SERVICE) as InputMethodManager
        val insetsCtrl = WindowInsetsControllerCompat(window, hiddenInput)

        if (imeVisible) {
            insetsCtrl.hide(WindowInsetsCompat.Type.ime())
            imm.hideSoftInputFromWindow(hiddenInput.windowToken, 0)
            hiddenInput.clearFocus()
        } else {
            hiddenInput.isFocusable = true
            hiddenInput.isFocusableInTouchMode = true
            hiddenInput.requestFocus()
            hiddenInput.postDelayed({
                hiddenInput.requestFocus()
                insetsCtrl.show(WindowInsetsCompat.Type.ime())
                imm.showSoftInput(hiddenInput, InputMethodManager.SHOW_IMPLICIT)
            }, 60)
        }
    }

    private fun adjustSurfaceAspect(videoW: Int, videoH: Int) {
        if (videoW <= 0 || videoH <= 0) return
        val pw = rootRemote.width
        val ph = rootRemote.height
        if (pw <= 0 || ph <= 0) return

        val videoAspect = videoW.toFloat() / videoH.toFloat()
        val viewAspect = pw.toFloat() / ph.toFloat()
        val lp = surfaceVideo.layoutParams as FrameLayout.LayoutParams
        if (viewAspect > videoAspect) {
            lp.height = ph
            lp.width = (ph * videoAspect).toInt()
        } else {
            lp.width = pw
            lp.height = (pw / videoAspect).toInt()
        }

        // Always center the remote screen in the middle of the phone screen (both Portrait & Landscape!)
        lp.gravity = Gravity.CENTER
        lp.topMargin = 0
        surfaceVideo.layoutParams = lp
        surfaceVideo.post { syncTouchViewport() }
    }

    private fun updateTelemetryLabel() {
        if (activeTransport.isNotEmpty()) {
            val shortNet = when {
                activeTransport.contains("Wi-Fi", true) -> "Wi-Fi"
                activeTransport.contains("P2P", true) -> "P2P"
                activeTransport.contains("Túnel", true) -> "Túnel"
                else -> activeTransport.replace("⚡", "").trim()
            }
            val rttStr = if (lastRttMs > 0) "${lastRttMs}ms" else "--"
            txtHudTelemetry.text = "$shortNet • ${lastFpsValue}fps • $rttStr"
        }
    }

    // === TextureView.SurfaceTextureListener ===

    override fun onSurfaceTextureAvailable(st: SurfaceTexture, width: Int, height: Int) {
        surfaceReady = true
        videoSurface?.release()
        val surf = Surface(st)
        videoSurface = surf
        decoder?.start(surf, encWidth, encHeight)
        client?.requestKeyframe()
        syncTouchViewport()
    }

    override fun onSurfaceTextureSizeChanged(st: SurfaceTexture, width: Int, height: Int) {
        syncTouchViewport()
    }

    override fun onSurfaceTextureDestroyed(st: SurfaceTexture): Boolean {
        surfaceReady = false
        decoder?.release()
        videoSurface?.release()
        videoSurface = null
        return true
    }

    override fun onSurfaceTextureUpdated(st: SurfaceTexture) {}

    // === ClientCallbacks ===

    override fun onStatus(message: String) {
        runOnUiThread {
            txtConnectStatus.text = message
        }
    }

    override fun onConnected(
        transportLabel: String,
        screenW: Int,
        screenH: Int,
        encW: Int,
        encH: Int,
        audioOn: Boolean,
        discoveredLanIp: String?
    ) {
        if (!discoveredLanIp.isNullOrBlank() && discoveredLanIp != host.lastLanIp) {
            store.saveOrUpdate(host.copy(lastLanIp = discoveredLanIp))
        }
        runOnUiThread {
            isConnectedToHost = true
            activeTransport = transportLabel
            touchController.screenWidth = screenW
            touchController.screenHeight = screenH
            encWidth = encW
            encHeight = encH
            audioEnabled = audioOn
            audioPlayer?.muted = !audioOn
            btnAudio.text = if (audioOn) "🔊 Som" else "🔇 Mudo"
            connectingOverlay.visibility = View.GONE
            adjustSurfaceAspect(encW, encH)
            if (surfaceReady) {
                decoder?.reconfigure(encW, encH)
                client?.requestKeyframe()
            }
            if (qualityPreset != 0) {
                client?.sendQualityPreset(qualityPreset)
                btnQuality.text = when (qualityPreset) {
                    1 -> "📺 720p"
                    2 -> "📶 4G"
                    else -> "⚡ 60fps"
                }
            }
            updateTelemetryLabel()
            uiHandler.postDelayed({ pushLocalClipboardIfChanged() }, 250)
        }
    }

    override fun onCursorPosition(normX: Int, normY: Int) {
        runOnUiThread {
            touchController.updateRemoteCursor(normX, normY)
        }
    }

    override fun onClipboardReceived(text: String) {
        runOnUiThread {
            if (text.isNotEmpty() && text != lastSyncedClipboard) {
                lastSyncedClipboard = text
                try {
                    clipboardManager.setPrimaryClip(ClipData.newPlainText("ZeroDesk", text))
                    Toast.makeText(this, "📋 Área de transferência sincronizada", Toast.LENGTH_SHORT).show()
                } catch (_: Exception) {}
            }
        }
    }

    override fun onScreenInfo(screenW: Int, screenH: Int, encW: Int, encH: Int) {
        runOnUiThread {
            touchController.screenWidth = screenW
            touchController.screenHeight = screenH
            encWidth = encW
            encHeight = encH
            adjustSurfaceAspect(encW, encH)
            if (surfaceReady) {
                decoder?.reconfigure(encW, encH)
                client?.requestKeyframe()
            }
        }
    }

    override fun onVideoFrame(data: ByteArray, isKeyframe: Boolean) {
        decoder?.decodeFrame(data, isKeyframe)
    }

    override fun onAudioPacket(data: ByteArray) {
        audioPlayer?.playAdpcmPacket(data)
    }

    override fun onTelemetry(rttMs: Long) {
        lastRttMs = rttMs
        runOnUiThread { updateTelemetryLabel() }
    }

    override fun onError(reason: String) {
        runOnUiThread {
            connectingOverlay.visibility = View.VISIBLE
            progressConnect.visibility = View.GONE
            txtConnectStatus.text = reason
        }
    }

    override fun onDisconnected() {
        runOnUiThread {
            if (!isFinishing && !isDestroyed) {
                connectingOverlay.visibility = View.VISIBLE
                progressConnect.visibility = View.GONE
                txtConnectStatus.text = "Conexão encerrada pelo notebook."
            }
        }
    }

    override fun onDestroy() {
        isConnectedToHost = false
        touchController.release()
        try { clipboardManager.removePrimaryClipChangedListener(clipboardListener) } catch (_: Exception) {}
        uiHandler.removeCallbacks(fpsTicker)
        globalLayoutListener?.let { rootRemote.viewTreeObserver.removeOnGlobalLayoutListener(it) }
        globalLayoutListener = null
        releaseAllStickyModifiers()
        client?.disconnect()
        decoder?.release()
        videoSurface?.release()
        videoSurface = null
        audioPlayer?.release()
        super.onDestroy()
    }
}
