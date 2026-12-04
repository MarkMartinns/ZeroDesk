package com.zerodesk.app

import android.app.Activity
import android.app.AlertDialog
import android.content.Intent
import android.net.Uri
import android.os.Build
import android.provider.Settings
import android.widget.LinearLayout
import android.widget.ProgressBar
import android.widget.TextView
import android.widget.Toast
import androidx.core.content.FileProvider
import okhttp3.OkHttpClient
import okhttp3.Request
import org.json.JSONObject
import java.io.File
import java.io.FileOutputStream
import java.util.concurrent.TimeUnit

data class ReleaseInfo(
    val versionName: String,
    val tagName: String,
    val releaseNotes: String,
    val apkDownloadUrl: String,
    val apkSizeBytes: Long
)

/**
 * Self-contained GitHub Releases auto-updater for ZeroDesk Android APK.
 * Queries https://api.github.com/repos/MarkMartinns/ZeroDesk/releases/latest,
 * compares semantic versions, downloads the signed APK into private app cache,
 * and launches the native Android Package Installer via FileProvider.
 */
object AppUpdater {
    private const val GITHUB_OWNER = "MarkMartinns"
    private const val GITHUB_REPO = "ZeroDesk"
    private const val LATEST_API_URL = "https://api.github.com/repos/$GITHUB_OWNER/$GITHUB_REPO/releases/latest"

    private val http = OkHttpClient.Builder()
        .connectTimeout(8, TimeUnit.SECONDS)
        .readTimeout(30, TimeUnit.SECONDS)
        .followRedirects(true)
        .followSslRedirects(true)
        .build()

    @Volatile private var pendingApkFile: File? = null

    fun resumePendingInstallIfAllowed(activity: Activity) {
        val file = pendingApkFile ?: return
        if (!file.exists()) {
            pendingApkFile = null
            return
        }
        if (Build.VERSION.SDK_INT < Build.VERSION_CODES.O || activity.packageManager.canRequestPackageInstalls()) {
            pendingApkFile = null
            triggerInstall(activity, file)
        }
    }

    fun getCurrentVersionName(activity: Activity): String {
        return try {
            val info = activity.packageManager.getPackageInfo(activity.packageName, 0)
            info.versionName ?: "1.0.0"
        } catch (_: Exception) {
            "1.0.0"
        }
    }

    fun checkForUpdate(activity: Activity, userInitiated: Boolean = false) {
        val currentVersion = getCurrentVersionName(activity)
        Thread({
            val release = fetchLatestRelease()
            activity.runOnUiThread {
                if (activity.isFinishing || activity.isDestroyed) return@runOnUiThread

                if (release == null) {
                    if (userInitiated) {
                        Toast.makeText(activity, "Não foi possível verificar atualizações agora.", Toast.LENGTH_SHORT).show()
                    }
                    return@runOnUiThread
                }

                if (isNewerVersion(release.versionName, currentVersion)) {
                    showUpdateDialog(activity, currentVersion, release)
                } else if (userInitiated) {
                    Toast.makeText(activity, "Você já está na versão mais recente (v$currentVersion).", Toast.LENGTH_SHORT).show()
                }
            }
        }, "ZeroDesk-UpdateCheck").apply {
            isDaemon = true
            start()
        }
    }

    private fun fetchLatestRelease(): ReleaseInfo? {
        return try {
            val req = Request.Builder()
                .url(LATEST_API_URL)
                .header("Accept", "application/vnd.github+json")
                .header("User-Agent", "ZeroDesk-Android")
                .get()
                .build()

            http.newCall(req).execute().use { resp ->
                if (!resp.isSuccessful) return null
                val jsonStr = resp.body?.string() ?: return null
                val obj = JSONObject(jsonStr)
                if (obj.optBoolean("draft", false)) return null

                val tag = obj.optString("tag_name", "").trim()
                val version = tag.removePrefix("v").removePrefix("V").trim()
                if (version.isEmpty()) return null

                val body = obj.optString("body", "").trim()
                val assets = obj.optJSONArray("assets") ?: return null

                var apkUrl = ""
                var apkSize = 0L
                for (i in 0 until assets.length()) {
                    val a = assets.getJSONObject(i)
                    val name = a.optString("name", "")
                    if (name.endsWith(".apk", ignoreCase = true)) {
                        apkUrl = a.optString("browser_download_url", "")
                        apkSize = a.optLong("size", 0L)
                        if (name.equals("ZeroDesk.apk", ignoreCase = true)) break
                    }
                }
                if (apkUrl.isEmpty()) return null

                ReleaseInfo(
                    versionName = version,
                    tagName = tag,
                    releaseNotes = body,
                    apkDownloadUrl = apkUrl,
                    apkSizeBytes = apkSize
                )
            }
        } catch (_: Exception) {
            null
        }
    }

    internal fun isNewerVersion(remote: String, local: String): Boolean {
        val rParts = remote.split("-", "+")[0].split(".").map { it.toIntOrNull() ?: 0 }
        val lParts = local.split("-", "+")[0].split(".").map { it.toIntOrNull() ?: 0 }
        val maxLen = maxOf(rParts.size, lParts.size)
        for (i in 0 until maxLen) {
            val rv = rParts.getOrElse(i) { 0 }
            val lv = lParts.getOrElse(i) { 0 }
            if (rv != lv) return rv > lv
        }
        return false
    }

    private fun showUpdateDialog(activity: Activity, currentVersion: String, release: ReleaseInfo) {
        val sizeMb = if (release.apkSizeBytes > 0) {
            String.format(" (%.1f MB)", release.apkSizeBytes / (1024.0 * 1024.0))
        } else ""

        val notesPreview = if (release.releaseNotes.isNotBlank()) {
            "\n\nNovidades:\n" + release.releaseNotes.take(450)
        } else ""

        AlertDialog.Builder(activity)
            .setTitle("Nova versão disponível: ${release.tagName}")
            .setMessage("Versão atual: v$currentVersion\nNova versão: v${release.versionName}$sizeMb$notesPreview")
            .setPositiveButton("Atualizar Agora") { _, _ ->
                downloadAndInstall(activity, release)
            }
            .setNegativeButton("Depois", null)
            .show()
    }

    private fun downloadAndInstall(activity: Activity, release: ReleaseInfo) {
        val density = activity.resources.displayMetrics.density
        val pad = (22 * density).toInt()
        val container = LinearLayout(activity).apply {
            orientation = LinearLayout.VERTICAL
            setPadding(pad, pad, pad, pad)
        }
        val txtProgress = TextView(activity).apply {
            text = "Baixando ZeroDesk ${release.tagName}..."
            textSize = 14f
        }
        val bar = ProgressBar(activity, null, android.R.attr.progressBarStyleHorizontal).apply {
            max = 100
            progress = 0
            isIndeterminate = release.apkSizeBytes <= 0
            val lp = LinearLayout.LayoutParams(
                LinearLayout.LayoutParams.MATCH_PARENT,
                LinearLayout.LayoutParams.WRAP_CONTENT
            )
            lp.topMargin = (14 * density).toInt()
            layoutParams = lp
        }
        container.addView(txtProgress)
        container.addView(bar)

        val cancelled = java.util.concurrent.atomic.AtomicBoolean(false)
        val dialog = AlertDialog.Builder(activity)
            .setTitle("Atualizando ZeroDesk")
            .setView(container)
            .setCancelable(false)
            .setNegativeButton("Cancelar") { _, _ -> cancelled.set(true) }
            .show()

        Thread({
            try {
                val updatesDir = File(activity.cacheDir, "updates")
                if (!updatesDir.exists()) updatesDir.mkdirs()
                // Clean older update APKs
                updatesDir.listFiles()?.forEach { it.delete() }
                val apkFile = File(updatesDir, "ZeroDesk-${release.versionName}.apk")

                val req = Request.Builder()
                    .url(release.apkDownloadUrl)
                    .header("User-Agent", "ZeroDesk-Android")
                    .get()
                    .build()

                http.newCall(req).execute().use { resp ->
                    if (!resp.isSuccessful) throw RuntimeException("HTTP ${resp.code}")
                    val body = resp.body ?: throw RuntimeException("Empty body")
                    val total = if (body.contentLength() > 0) body.contentLength() else release.apkSizeBytes

                    body.byteStream().use { input ->
                        FileOutputStream(apkFile).use { output ->
                            val buf = ByteArray(16 * 1024)
                            var downloaded = 0L
                            var lastUiMs = 0L
                            while (true) {
                                if (cancelled.get()) return@Thread
                                val n = input.read(buf)
                                if (n <= 0) break
                                output.write(buf, 0, n)
                                downloaded += n

                                val now = System.currentTimeMillis()
                                if (now - lastUiMs >= 100) {
                                    lastUiMs = now
                                    val pct = if (total > 0) ((downloaded * 100) / total).toInt().coerceIn(0, 100) else 0
                                    val dlMb = downloaded / (1024.0 * 1024.0)
                                    val totMb = total / (1024.0 * 1024.0)
                                    activity.runOnUiThread {
                                        if (total > 0) {
                                            bar.isIndeterminate = false
                                            bar.progress = pct
                                            txtProgress.text = String.format("Baixando... %d%% (%.1f / %.1f MB)", pct, dlMb, totMb)
                                        } else {
                                            txtProgress.text = String.format("Baixando... %.1f MB", dlMb)
                                        }
                                    }
                                }
                            }
                            output.flush()
                        }
                    }
                }

                if (cancelled.get()) {
                    apkFile.delete()
                    return@Thread
                }

                activity.runOnUiThread {
                    try { dialog.dismiss() } catch (_: Exception) {}
                    triggerInstall(activity, apkFile)
                }
            } catch (ex: Exception) {
                activity.runOnUiThread {
                    try { dialog.dismiss() } catch (_: Exception) {}
                    if (!cancelled.get()) {
                        Toast.makeText(activity, "Erro ao baixar atualização: ${ex.message}", Toast.LENGTH_LONG).show()
                    }
                }
            }
        }, "ZeroDesk-UpdateDownload").apply {
            isDaemon = true
            start()
        }
    }

    private fun triggerInstall(activity: Activity, apkFile: File) {
        if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.O && !activity.packageManager.canRequestPackageInstalls()) {
            pendingApkFile = apkFile
            AlertDialog.Builder(activity)
                .setTitle("Permissão necessária")
                .setMessage("Ative 'Permitir desta fonte' para o ZeroDesk instalar a atualização automaticamente. Ao voltar para o app, a instalação abrirá sozinha.")
                .setPositiveButton("Abrir Configurações") { _, _ ->
                    val intent = Intent(
                        Settings.ACTION_MANAGE_UNKNOWN_APP_SOURCES,
                        Uri.parse("package:${activity.packageName}")
                    )
                    activity.startActivity(intent)
                }
                .setNegativeButton("Cancelar") { _, _ -> pendingApkFile = null }
                .show()
            return
        }

        pendingApkFile = null
        val uri = FileProvider.getUriForFile(activity, "${activity.packageName}.fileprovider", apkFile)
        val installIntent = Intent(Intent.ACTION_VIEW).apply {
            setDataAndType(uri, "application/vnd.android.package-archive")
            addFlags(Intent.FLAG_ACTIVITY_NEW_TASK)
            addFlags(Intent.FLAG_GRANT_READ_URI_PERMISSION)
        }
        activity.startActivity(installIntent)
    }
}
