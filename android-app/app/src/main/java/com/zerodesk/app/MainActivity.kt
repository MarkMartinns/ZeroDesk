package com.zerodesk.app

import android.app.AlertDialog
import android.content.Intent
import android.os.Bundle
import android.view.LayoutInflater
import android.view.View
import android.widget.Button
import android.widget.EditText
import android.widget.LinearLayout
import android.widget.TextView
import android.widget.Toast
import androidx.appcompat.app.AppCompatActivity
import com.journeyapps.barcodescanner.ScanContract
import com.journeyapps.barcodescanner.ScanOptions

class MainActivity : AppCompatActivity() {

    private lateinit var store: HostStore
    private lateinit var containerSaved: LinearLayout
    private lateinit var txtNoSaved: TextView
    private lateinit var containerLan: LinearLayout
    private lateinit var txtNoLan: TextView

    private var lanDiscovery: LanDiscovery? = null
    private var lastLanHosts: List<DiscoveredHost> = emptyList()

    private val qrLauncher = registerForActivityResult(ScanContract()) { result ->
        val raw = result.contents ?: return@registerForActivityResult
        handleQrPayload(raw)
    }

    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        setContentView(R.layout.activity_main)

        store = HostStore(this)
        containerSaved = findViewById(R.id.containerSaved)
        txtNoSaved = findViewById(R.id.txtNoSaved)
        containerLan = findViewById(R.id.containerLan)
        txtNoLan = findViewById(R.id.txtNoLan)

        findViewById<Button>(R.id.btnScanQr).setOnClickListener {
            val opts = ScanOptions().apply {
                setDesiredBarcodeFormats(ScanOptions.QR_CODE)
                setPrompt("Aponte a câmera para o QR Code no ZeroDesk Host")
                setBeepEnabled(true)
                setOrientationLocked(true)
            }
            qrLauncher.launch(opts)
        }

        findViewById<Button>(R.id.btnAddManual).setOnClickListener {
            showAddOrEditDialog(null)
        }

        val btnUpdate = findViewById<TextView>(R.id.btnCheckUpdate)
        btnUpdate.text = "v${AppUpdater.getCurrentVersionName(this)} ↻"
        btnUpdate.setOnClickListener {
            Toast.makeText(this, "Verificando atualizações no GitHub...", Toast.LENGTH_SHORT).show()
            AppUpdater.checkForUpdate(this, userInitiated = true)
        }

        findViewById<View>(R.id.btnSettings).setOnClickListener {
            startActivity(Intent(this, SettingsActivity::class.java))
        }

        findViewById<Button>(R.id.btnShareThisScreen).setOnClickListener {
            startActivity(Intent(this, ShareScreenActivity::class.java))
        }

        // Keep ZeroDesk running lightly in background & start automatically on Android boot
        BackgroundHostService.ensureRunning(this)

        // Silent background check against GitHub Releases on launch
        AppUpdater.checkForUpdate(this, userInitiated = false)

        lanDiscovery = LanDiscovery { list ->
            runOnUiThread {
                lastLanHosts = list
                renderLanHosts(list)
                renderSavedHosts()
            }
        }
    }

    override fun onResume() {
        super.onResume()
        renderSavedHosts()
        lanDiscovery?.start()
        AppUpdater.resumePendingInstallIfAllowed(this)
    }

    override fun onPause() {
        super.onPause()
        lanDiscovery?.stop()
    }

    private fun handleQrPayload(raw: String) {
        // Expected: ZD|<HostId>|<Pin>|<Name>|<LanIp>|<TcpPort>
        val parts = raw.trim().split('|')
        if (parts.size >= 3 && parts[0] == "ZD") {
            val host = SavedHost(
                hostId = Crypto.normalizeHostId(parts[1]),
                pin = parts[2].trim(),
                name = parts.getOrNull(3)?.ifBlank { "Notebook" } ?: "Notebook",
                lastLanIp = parts.getOrNull(4)?.trim() ?: "",
                tcpPort = parts.getOrNull(5)?.toIntOrNull() ?: 59000
            )
            store.saveOrUpdate(host)
            renderSavedHosts()
            Toast.makeText(this, "Notebook '${host.name}' pareado!", Toast.LENGTH_SHORT).show()
            launchRemote(host)
        } else {
            Toast.makeText(this, "QR Code inválido. Escaneie o QR exibido no ZeroDeskHost.exe.", Toast.LENGTH_LONG).show()
        }
    }

    private fun renderSavedHosts() {
        val saved = store.loadAll()
        containerSaved.removeAllViews()
        txtNoSaved.visibility = if (saved.isEmpty()) View.VISIBLE else View.GONE

        val inflater = LayoutInflater.from(this)
        for (h in saved) {
            val lanMatch = lastLanHosts.firstOrNull { Crypto.normalizeHostId(it.hostId) == Crypto.normalizeHostId(h.hostId) }
            val effectiveHost = if (lanMatch != null) h.copy(lastLanIp = lanMatch.lanIp, tcpPort = lanMatch.tcpPort, udpPort = lanMatch.udpPort) else h

            val card = inflater.inflate(R.layout.item_host, containerSaved, false)
            card.findViewById<TextView>(R.id.txtHostName).text = h.name
            val modeTxt = if (lanMatch != null) "⚡ Wi-Fi Local (${lanMatch.lanIp})" else if (h.hostId.isNotBlank()) "🌐 Wi-Fi + Internet Sem VPN" else h.lastLanIp
            card.findViewById<TextView>(R.id.txtHostMeta).text = "${h.hostId.ifBlank { h.lastLanIp }}  •  $modeTxt"
            card.findViewById<TextView>(R.id.txtBadge).text = if (lanMatch != null) "⚡ Conectar" else "Conectar"

            card.setOnClickListener { launchRemote(effectiveHost) }
            card.setOnLongClickListener {
                AlertDialog.Builder(this)
                    .setTitle(h.name)
                    .setItems(arrayOf("Editar", "Remover")) { _, which ->
                        if (which == 0) showAddOrEditDialog(h)
                        else {
                            store.remove(h)
                            renderSavedHosts()
                        }
                    }
                    .show()
                true
            }
            containerSaved.addView(card)
        }
    }

    private fun renderLanHosts(list: List<DiscoveredHost>) {
        containerLan.removeAllViews()
        txtNoLan.visibility = if (list.isEmpty()) View.VISIBLE else View.GONE

        val savedMap = store.loadAll().associateBy { Crypto.normalizeHostId(it.hostId) }
        val inflater = LayoutInflater.from(this)

        for (d in list) {
            val card = inflater.inflate(R.layout.item_host, containerLan, false)
            val prefix = if (d.platform == "AND") "📱 " else "💻 "
            card.findViewById<TextView>(R.id.txtHostName).text = prefix + d.name
            card.findViewById<TextView>(R.id.txtHostMeta).text = "${d.hostId}  •  ${d.lanIp} (${d.screenW}x${d.screenH})"
            card.findViewById<TextView>(R.id.txtBadge).text = "⚡ Wi-Fi"

            card.setOnClickListener {
                val existing = savedMap[Crypto.normalizeHostId(d.hostId)]
                if (existing != null && existing.pin.isNotBlank()) {
                    val updated = existing.copy(lastLanIp = d.lanIp, tcpPort = d.tcpPort, udpPort = d.udpPort)
                    store.saveOrUpdate(updated)
                    launchRemote(updated)
                } else {
                    promptPinAndConnect(d)
                }
            }
            containerLan.addView(card)
        }
    }

    private fun promptPinAndConnect(d: DiscoveredHost) {
        val edt = EditText(this).apply {
            hint = "Digite o PIN de 6 dígitos do notebook"
            setPadding(40, 30, 40, 30)
        }
        AlertDialog.Builder(this)
            .setTitle("Conectar a ${d.name}")
            .setMessage("ID: ${d.hostId} (${d.lanIp})")
            .setView(edt)
            .setPositiveButton("Conectar") { _, _ ->
                val pin = edt.text.toString().trim()
                if (pin.length < 4) {
                    Toast.makeText(this, "Informe o PIN do notebook", Toast.LENGTH_SHORT).show()
                    return@setPositiveButton
                }
                val h = SavedHost(d.hostId, d.name, pin, d.lanIp, d.tcpPort, d.udpPort)
                store.saveOrUpdate(h)
                renderSavedHosts()
                launchRemote(h)
            }
            .setNegativeButton("Cancelar", null)
            .show()
    }

    private fun showAddOrEditDialog(existing: SavedHost?) {
        val view = LayoutInflater.from(this).inflate(R.layout.dialog_add_host, null)
        val edtId = view.findViewById<EditText>(R.id.edtHostId)
        val edtPin = view.findViewById<EditText>(R.id.edtPin)
        val edtName = view.findViewById<EditText>(R.id.edtName)
        val edtIp = view.findViewById<EditText>(R.id.edtLanIp)

        if (existing != null) {
            edtId.setText(existing.hostId)
            edtPin.setText(existing.pin)
            edtName.setText(existing.name)
            edtIp.setText(existing.lastLanIp)
        }

        AlertDialog.Builder(this)
            .setTitle(if (existing == null) "Adicionar Notebook" else "Editar Notebook")
            .setView(view)
            .setPositiveButton("Salvar e Conectar") { _, _ ->
                val id = Crypto.normalizeHostId(edtId.text.toString())
                val pin = edtPin.text.toString().trim()
                val ip = edtIp.text.toString().trim()
                val name = edtName.text.toString().trim().ifBlank { if (id.isNotBlank()) id else ip.ifBlank { "Notebook" } }
                if (id.isBlank() && ip.isBlank()) {
                    Toast.makeText(this, "Informe o ID do Notebook ou IP Local.", Toast.LENGTH_SHORT).show()
                    return@setPositiveButton
                }
                if (pin.length < 4) {
                    Toast.makeText(this, "Informe o PIN (mínimo 4 dígitos).", Toast.LENGTH_SHORT).show()
                    return@setPositiveButton
                }
                val host = SavedHost(id, name, pin, ip, 59000, 59001)
                store.saveOrUpdate(host)
                renderSavedHosts()
                launchRemote(host)
            }
            .setNegativeButton("Cancelar", null)
            .show()
    }

    private fun launchRemote(host: SavedHost) {
        val intent = Intent(this, RemoteActivity::class.java).apply {
            putExtra("hostId", host.hostId)
            putExtra("name", host.name)
            putExtra("pin", host.pin)
            putExtra("lanIp", host.lastLanIp)
            putExtra("tcpPort", host.tcpPort)
            putExtra("udpPort", host.udpPort)
        }
        startActivity(intent)
    }
}
