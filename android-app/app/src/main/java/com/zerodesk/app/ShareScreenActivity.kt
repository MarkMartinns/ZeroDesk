package com.zerodesk.app

import android.Manifest
import android.app.Activity
import android.content.Context
import android.content.Intent
import android.content.pm.PackageManager
import android.graphics.Bitmap
import android.graphics.Color
import android.media.projection.MediaProjectionManager
import android.os.Build
import android.os.Bundle
import android.provider.Settings
import android.view.View
import android.widget.Button
import android.widget.EditText
import android.widget.ImageView
import android.widget.TextView
import android.widget.Toast
import androidx.activity.result.contract.ActivityResultContracts
import androidx.appcompat.app.AppCompatActivity
import androidx.core.content.ContextCompat
import com.google.zxing.BarcodeFormat
import com.google.zxing.qrcode.QRCodeWriter
import java.net.Inet4Address
import java.net.NetworkInterface

class ShareScreenActivity : AppCompatActivity() {

    private lateinit var prefs: AppPrefs
    private lateinit var txtStatus: TextView
    private lateinit var txtA11y: TextView
    private lateinit var txtQrHint: TextView
    private lateinit var btnToggle: Button
    private lateinit var edtPin: EditText
    private lateinit var imgQr: ImageView
    private lateinit var txtLanIp: TextView

    private val notifPermLauncher = registerForActivityResult(
        ActivityResultContracts.RequestPermission()
    ) { requestScreenCapture() }

    private val captureLauncher = registerForActivityResult(
        ActivityResultContracts.StartActivityForResult()
    ) { res ->
        if (res.resultCode == Activity.RESULT_OK && res.data != null) {
            val svc = Intent(this, ScreenShareService::class.java).apply {
                action = ScreenShareService.ACTION_START
                putExtra(ScreenShareService.EXTRA_RESULT_CODE, res.resultCode)
                putExtra(ScreenShareService.EXTRA_RESULT_DATA, res.data)
            }
            try {
                if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.O) {
                    startForegroundService(svc)
                } else {
                    startService(svc)
                }
            } catch (e: Exception) {
                Toast.makeText(this, "Erro ao iniciar compartilhamento: ${e.message}", Toast.LENGTH_LONG).show()
            }
            refreshUi()
        } else {
            Toast.makeText(this, "Permissão de captura negada.", Toast.LENGTH_SHORT).show()
        }
    }

    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        setContentView(R.layout.activity_share)
        prefs = AppPrefs(this)

        findViewById<View>(R.id.btnBackShare).setOnClickListener { finish() }

        txtStatus = findViewById(R.id.txtShareStatus)
        txtA11y = findViewById(R.id.txtA11yStatus)
        txtQrHint = findViewById(R.id.txtQrHint)
        btnToggle = findViewById(R.id.btnToggleShare)
        edtPin = findViewById(R.id.edtSharePin)
        imgQr = findViewById(R.id.imgShareQr)
        txtLanIp = findViewById(R.id.txtShareLanIp)

        findViewById<TextView>(R.id.txtShareHostId).text = prefs.androidHostId
        edtPin.setText(prefs.androidHostPin)

        findViewById<Button>(R.id.btnSaveSharePin).setOnClickListener {
            val p = edtPin.text.toString().trim()
            if (p.length < 4) {
                Toast.makeText(this, "O PIN precisa ter pelo menos 4 dígitos.", Toast.LENGTH_SHORT).show()
                return@setOnClickListener
            }
            prefs.androidHostPin = p
            renderQr()
            Toast.makeText(this, "PIN salvo!", Toast.LENGTH_SHORT).show()
        }

        findViewById<Button>(R.id.btnOpenA11y).setOnClickListener {
            try {
                startActivity(Intent(Settings.ACTION_ACCESSIBILITY_SETTINGS))
            } catch (_: Exception) {
                Toast.makeText(this, "Abra Configurações > Acessibilidade > ZeroDesk", Toast.LENGTH_LONG).show()
            }
        }

        btnToggle.setOnClickListener {
            if (ScreenShareService.isRunning) {
                val stop = Intent(this, ScreenShareService::class.java).apply {
                    action = ScreenShareService.ACTION_STOP
                }
                startService(stop)
                refreshUi()
            } else {
                if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.TIRAMISU &&
                    ContextCompat.checkSelfPermission(this, Manifest.permission.POST_NOTIFICATIONS) != PackageManager.PERMISSION_GRANTED
                ) {
                    notifPermLauncher.launch(Manifest.permission.POST_NOTIFICATIONS)
                } else {
                    requestScreenCapture()
                }
            }
        }

        ScreenShareService.onStatusListener = { msg ->
            runOnUiThread {
                txtStatus.text = msg
                refreshButtonState()
                updateNetworkInfoLabel()
            }
        }

        renderQr()
        // Focus the primary Start/Stop button immediately for Android TV / Projector remotes!
        btnToggle.requestFocus()
    }

    override fun onResume() {
        super.onResume()
        renderQr()
        refreshUi()
    }

    override fun onDestroy() {
        ScreenShareService.onStatusListener = null
        super.onDestroy()
    }

    private fun requestScreenCapture() {
        try {
            val mgr = getSystemService(Context.MEDIA_PROJECTION_SERVICE) as MediaProjectionManager
            captureLauncher.launch(mgr.createScreenCaptureIntent())
        } catch (e: Exception) {
            Toast.makeText(this, "Captura de tela indisponível neste dispositivo: ${e.message}", Toast.LENGTH_LONG).show()
        }
    }

    private fun refreshUi() {
        val a11yOk = ZeroDeskAccessibilityService.isEnabled()
        if (a11yOk) {
            txtA11y.text = "✓ Controle de Toque (Acessibilidade): Ativo"
            txtA11y.setTextColor(Color.parseColor("#00E5A0"))
        } else {
            txtA11y.text = "⚠ Controle de Toque (Acessibilidade): Desativado (somente visualização)"
            txtA11y.setTextColor(Color.parseColor("#FBBF24"))
        }
        txtStatus.text = if (ScreenShareService.isRunning) {
            ScreenShareService.statusText
        } else {
            "⚠ Desligado — Clique no botão verde acima antes de conectar!"
        }
        refreshButtonState()
        updateNetworkInfoLabel()
    }

    private fun refreshButtonState() {
        if (ScreenShareService.isRunning) {
            btnToggle.text = "■ Parar Compartilhamento"
            btnToggle.backgroundTintList = android.content.res.ColorStateList.valueOf(Color.parseColor("#DC2626"))
            btnToggle.setTextColor(Color.WHITE)
            txtStatus.setTextColor(Color.parseColor("#00E5A0"))
            imgQr.alpha = 1.0f
            txtQrHint.text = "● ATIVO — Escaneie o QR Code ou toque neste dispositivo no Wi-Fi!"
            txtQrHint.setTextColor(Color.parseColor("#00E5A0"))
        } else {
            btnToggle.text = "▶ Iniciar Compartilhamento de Tela"
            btnToggle.backgroundTintList = android.content.res.ColorStateList.valueOf(Color.parseColor("#00E5A0"))
            btnToggle.setTextColor(Color.parseColor("#071318"))
            txtStatus.setTextColor(Color.parseColor("#FBBF24"))
            imgQr.alpha = 0.35f
            txtQrHint.text = "Ative o compartilhamento acima para liberar a conexão"
            txtQrHint.setTextColor(Color.parseColor("#FBBF24"))
        }
    }

    private fun updateNetworkInfoLabel() {
        val ip = getLocalIpv4()
        val lanPart = if (ip.isNotEmpty()) "Wi-Fi: $ip:59000" else "Sem Wi-Fi (Dados Móveis)"
        if (ScreenShareService.isRunning) {
            val stunPart = if (ScreenShareService.activeStunReady) "P2P: OK" else "P2P: ..."
            val tunPart = when {
                ScreenShareService.activeTunnelReady -> "Túnel 4G/CGNAT: Ativo"
                ScreenShareService.lastTunnelError.isNotEmpty() -> "Túnel 4G: Reconectando"
                else -> "Túnel 4G/CGNAT: Conectando..."
            }
            txtLanIp.text = "$lanPart  •  $stunPart  •  $tunPart"
        } else {
            txtLanIp.text = "$lanPart  •  Wi-Fi + P2P + Túnel 4G/CGNAT prontos"
        }
    }

    private fun renderQr() {
        val ip = getLocalIpv4()
        updateNetworkInfoLabel()
        val name = Build.MODEL.replace("|", "").ifBlank { "Android" }
        val payload = "ZD|${prefs.androidHostId}|${prefs.androidHostPin}|$name|$ip|59000"
        try {
            val matrix = QRCodeWriter().encode(payload, BarcodeFormat.QR_CODE, 420, 420)
            val bmp = Bitmap.createBitmap(420, 420, Bitmap.Config.RGB_565)
            for (y in 0 until 420) {
                for (x in 0 until 420) {
                    bmp.setPixel(x, y, if (matrix.get(x, y)) Color.rgb(15, 23, 42) else Color.WHITE)
                }
            }
            imgQr.setImageBitmap(bmp)
        } catch (_: Exception) {}
    }

    private fun getLocalIpv4(): String {
        var fallback = ""
        try {
            val ifs = NetworkInterface.getNetworkInterfaces()
            while (ifs.hasMoreElements()) {
                val ni = ifs.nextElement()
                if (!ni.isUp || ni.isLoopback) continue
                val n = ni.name.lowercase()
                val addrs = ni.inetAddresses
                while (addrs.hasMoreElements()) {
                    val a = addrs.nextElement()
                    if (a is Inet4Address && !a.isLoopbackAddress) {
                        val ip = a.hostAddress ?: continue
                        if (n.startsWith("wlan") || n.startsWith("eth") || n.startsWith("en")) {
                            return ip
                        }
                        if (fallback.isEmpty()) fallback = ip
                    }
                }
            }
        } catch (_: Exception) {}
        return fallback
    }
}
