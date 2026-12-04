package com.zerodesk.app

import android.app.AlertDialog
import android.content.ClipData
import android.content.ClipboardManager
import android.content.Context
import android.content.Intent
import android.content.res.ColorStateList
import android.graphics.Color
import android.net.Uri
import android.os.Build
import android.os.Bundle
import android.os.PowerManager
import android.provider.Settings
import android.view.View
import android.widget.Button
import android.widget.SeekBar
import android.widget.TextView
import android.widget.Toast
import androidx.appcompat.app.AppCompatActivity
import androidx.appcompat.widget.SwitchCompat

class SettingsActivity : AppCompatActivity() {

    private lateinit var prefs: AppPrefs

    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        setContentView(R.layout.activity_settings)
        prefs = AppPrefs(this)

        findViewById<View>(R.id.btnBackSettings).setOnClickListener { finish() }

        // Trackpad sensitivity: 20%..200% (progress 0..180 -> +20)
        val txtTrackVal = findViewById<TextView>(R.id.txtTrackpadSensValue)
        val seekTrack = findViewById<SeekBar>(R.id.seekTrackpadSens)
        val initTrackPct = (prefs.trackpadSensitivity * 100).toInt().coerceIn(20, 200)
        seekTrack.progress = initTrackPct - 20
        txtTrackVal.text = "$initTrackPct%"
        seekTrack.setOnSeekBarChangeListener(object : SeekBar.OnSeekBarChangeListener {
            override fun onProgressChanged(sb: SeekBar?, progress: Int, fromUser: Boolean) {
                val pct = progress + 20
                txtTrackVal.text = "$pct%"
                prefs.trackpadSensitivity = pct / 100f
            }
            override fun onStartTrackingTouch(sb: SeekBar?) {}
            override fun onStopTrackingTouch(sb: SeekBar?) {}
        })

        // Scroll sensitivity: 30%..200% (progress 0..170 -> +30)
        val txtScrollVal = findViewById<TextView>(R.id.txtScrollSensValue)
        val seekScroll = findViewById<SeekBar>(R.id.seekScrollSens)
        val initScrollPct = (prefs.scrollSensitivity * 100).toInt().coerceIn(30, 200)
        seekScroll.progress = initScrollPct - 30
        txtScrollVal.text = "$initScrollPct%"
        seekScroll.setOnSeekBarChangeListener(object : SeekBar.OnSeekBarChangeListener {
            override fun onProgressChanged(sb: SeekBar?, progress: Int, fromUser: Boolean) {
                val pct = progress + 30
                txtScrollVal.text = "$pct%"
                prefs.scrollSensitivity = pct / 100f
            }
            override fun onStartTrackingTouch(sb: SeekBar?) {}
            override fun onStopTrackingTouch(sb: SeekBar?) {}
        })

        // Zoom follows mouse
        val swZoom = findViewById<SwitchCompat>(R.id.switchZoomFollow)
        swZoom.isChecked = prefs.zoomFollowsCursor
        swZoom.setOnCheckedChangeListener { _, isChecked ->
            prefs.zoomFollowsCursor = isChecked
        }

        // Default quality selector
        val btnQ0 = findViewById<Button>(R.id.btnQualUltra)
        val btnQ1 = findViewById<Button>(R.id.btnQualBal)
        val btnQ2 = findViewById<Button>(R.id.btnQual4g)
        fun refreshQualityButtons() {
            val cur = prefs.defaultQuality
            listOf(btnQ0 to 0, btnQ1 to 1, btnQ2 to 2).forEach { (btn, idx) ->
                if (cur == idx) {
                    btn.backgroundTintList = ColorStateList.valueOf(Color.parseColor("#00E5A0"))
                    btn.setTextColor(Color.parseColor("#071318"))
                } else {
                    btn.backgroundTintList = ColorStateList.valueOf(Color.parseColor("#1E293B"))
                    btn.setTextColor(Color.parseColor("#F1F5F9"))
                }
            }
        }
        refreshQualityButtons()
        btnQ0.setOnClickListener { prefs.defaultQuality = 0; refreshQualityButtons() }
        btnQ1.setOnClickListener { prefs.defaultQuality = 1; refreshQualityButtons() }
        btnQ2.setOnClickListener { prefs.defaultQuality = 2; refreshQualityButtons() }

        // Auto-start & background standby switch
        val swBg = findViewById<SwitchCompat>(R.id.switchAutoStartBg)
        swBg.isChecked = prefs.autoStartBackground
        swBg.setOnCheckedChangeListener { _, isChecked ->
            prefs.autoStartBackground = isChecked
            if (isChecked) {
                BackgroundHostService.ensureRunning(this)
                Toast.makeText(this, "Segundo plano & inicialização automática ativados!", Toast.LENGTH_SHORT).show()
            } else {
                BackgroundHostService.stop(this)
                Toast.makeText(this, "Segundo plano desativado.", Toast.LENGTH_SHORT).show()
            }
        }

        // Ignore battery optimizations button
        val btnBattery = findViewById<Button>(R.id.btnIgnoreBattery)
        fun refreshBatteryBtn() {
            if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.M) {
                val pm = getSystemService(Context.POWER_SERVICE) as PowerManager
                if (pm.isIgnoringBatteryOptimizations(packageName)) {
                    btnBattery.text = "✓ Otimização de bateria já desativada"
                    btnBattery.setTextColor(Color.parseColor("#00E5A0"))
                }
            }
        }
        refreshBatteryBtn()
        btnBattery.setOnClickListener {
            if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.M) {
                try {
                    val intent = Intent(Settings.ACTION_REQUEST_IGNORE_BATTERY_OPTIMIZATIONS).apply {
                        data = Uri.parse("package:$packageName")
                    }
                    startActivity(intent)
                } catch (_: Exception) {
                    try {
                        startActivity(Intent(Settings.ACTION_IGNORE_BATTERY_OPTIMIZATION_SETTINGS))
                    } catch (_: Exception) {
                        Toast.makeText(this, "Ajuste em Configurações > Bateria > ZeroDesk > Sem restrições.", Toast.LENGTH_LONG).show()
                    }
                }
            }
        }

        // Support copy buttons
        findViewById<View>(R.id.rowCopyUsdt).setOnClickListener {
            copyToClipboard("USDT (ERC-20)", "0x657d8ad06ef005e590d865deb250c132d6b41881")
        }
        findViewById<View>(R.id.rowCopyBtc).setOnClickListener {
            copyToClipboard("Bitcoin (BTC)", "14jUUczHn9KrGJNCuFCR6GaEXgsUniri46")
        }

        // About & License
        val ver = AppUpdater.getCurrentVersionName(this)
        findViewById<TextView>(R.id.txtAboutVersion).text = "⚡ ZeroDesk v$ver"

        findViewById<Button>(R.id.btnOpenGithub).setOnClickListener {
            try {
                startActivity(Intent(Intent.ACTION_VIEW, Uri.parse("https://github.com/MarkMartinns/ZeroDesk")))
            } catch (_: Exception) {}
        }

        findViewById<Button>(R.id.btnShowLicense).setOnClickListener {
            AlertDialog.Builder(this)
                .setTitle("Licença MIT — ZeroDesk")
                .setMessage(
                    "MIT License\n\nCopyright (c) 2026 Mark Martins (@MarkMartinns)\n\n" +
                        "É concedida permissão, gratuitamente, a qualquer pessoa que obtenha uma cópia deste software e arquivos de documentação associados, para lidar com o Software sem restrição, incluindo direitos de uso, cópia, modificação, fusão, publicação, distribuição, sublicenciamento e/ou venda de cópias do Software, sujeito à inclusão do aviso de direitos autorais acima.\n\n" +
                        "O SOFTWARE É FORNECIDO \"COMO ESTÁ\", SEM GARANTIA DE QUALQUER TIPO."
                )
                .setPositiveButton("Fechar", null)
                .show()
        }

        findViewById<Button>(R.id.btnCheckUpdateSettings).setOnClickListener {
            Toast.makeText(this, "Verificando atualizações no GitHub...", Toast.LENGTH_SHORT).show()
            AppUpdater.checkForUpdate(this, userInitiated = true)
        }
    }

    private fun copyToClipboard(label: String, address: String) {
        val cm = getSystemService(Context.CLIPBOARD_SERVICE) as ClipboardManager
        cm.setPrimaryClip(ClipData.newPlainText(label, address))
        Toast.makeText(this, "Chave $label copiada! Obrigado pelo apoio ❤️", Toast.LENGTH_SHORT).show()
    }
}
