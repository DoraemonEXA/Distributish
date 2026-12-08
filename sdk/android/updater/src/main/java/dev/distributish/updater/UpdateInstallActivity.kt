package dev.distributish.updater

import android.app.Activity
import android.app.PendingIntent
import android.content.Context
import android.content.Intent
import android.content.ActivityNotFoundException
import android.content.pm.PackageInstaller
import android.net.Uri
import android.os.Bundle
import android.provider.Settings
import android.view.Gravity
import android.widget.TextView
import android.widget.Toast
import java.io.File
import java.util.concurrent.atomic.AtomicBoolean

internal class UpdateInstallActivity : Activity() {
    private lateinit var apk: File
    private var build: Long = -1
    private var waitingForPermission = false
    private var permissionActivityStopped = false

    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        if (handleInstallStatus(intent)) return
        apk = File(intent.getStringExtra(EXTRA_APK) ?: run { finish(); return })
        build = intent.getLongExtra(EXTRA_BUILD, -1)
        waitingForPermission = savedInstanceState?.getBoolean(STATE_WAITING_FOR_PERMISSION) == true
        showPreparingView()
        if (resumeCommittedSession()) return
        if (waitingForPermission) return
        if (!packageManager.canRequestPackageInstalls()) requestInstallPermission() else install()
    }

    override fun onSaveInstanceState(outState: Bundle) {
        outState.putBoolean(STATE_WAITING_FOR_PERMISSION, waitingForPermission)
        super.onSaveInstanceState(outState)
    }

    override fun onStop() {
        if (waitingForPermission) permissionActivityStopped = true
        super.onStop()
    }

    override fun onResume() {
        super.onResume()
        if (waitingForPermission && permissionActivityStopped) handleInstallPermissionResult()
    }

    override fun onNewIntent(intent: Intent) {
        super.onNewIntent(intent)
        handleInstallStatus(intent)
    }

    private fun handleInstallStatus(intent: Intent): Boolean {
        when (intent.getIntExtra(EXTRA_INSTALL_STATUS, Int.MIN_VALUE)) {
            PackageInstaller.STATUS_SUCCESS -> finish()
            Int.MIN_VALUE -> return false
            else -> {
                UpdateInstallState.clear(this)
                Toast.makeText(
                    this,
                    intent.getStringExtra(EXTRA_INSTALL_MESSAGE) ?: "安装被取消或失败。",
                    Toast.LENGTH_LONG,
                ).show()
                finish()
            }
        }
        return true
    }

    @Deprecated("Uses the platform settings activity result on the API 26 minimum.")
    override fun onActivityResult(requestCode: Int, resultCode: Int, data: Intent?) {
        super.onActivityResult(requestCode, resultCode, data)
        if (requestCode != REQUEST_INSTALL_PERMISSION) return
        handleInstallPermissionResult()
    }

    private fun handleInstallPermissionResult() {
        waitingForPermission = false
        permissionActivityStopped = false
        if (packageManager.canRequestPackageInstalls()) {
            install()
        } else {
            Toast.makeText(this, "未允许安装来自此应用的更新。", Toast.LENGTH_LONG).show()
            finish()
        }
    }

    private fun requestInstallPermission() {
        val intent = Intent(
            Settings.ACTION_MANAGE_UNKNOWN_APP_SOURCES,
            Uri.parse("package:$packageName"),
        )
        try {
            waitingForPermission = true
            @Suppress("DEPRECATION")
            startActivityForResult(intent, REQUEST_INSTALL_PERMISSION)
        } catch (_: ActivityNotFoundException) {
            waitingForPermission = false
            Toast.makeText(this, "此设备无法打开安装来源设置。", Toast.LENGTH_LONG).show()
            finish()
        }
    }

    private fun install() {
        if (!ActiveInstallWriter.begin()) {
            showPreparingView()
            return
        }
        Thread {
            var createdSession = -1
            try {
                ApkIdentity.verifyCandidate(this, apk, build)
                val params = PackageInstaller.SessionParams(PackageInstaller.SessionParams.MODE_FULL_INSTALL).apply {
                    setAppPackageName(packageName)
                    setSize(apk.length())
                    if (android.os.Build.VERSION.SDK_INT >= 31) {
                        setRequireUserAction(PackageInstaller.SessionParams.USER_ACTION_REQUIRED)
                    }
                }
                val installer = packageManager.packageInstaller
                val sessionId = installer.createSession(params)
                createdSession = sessionId
                UpdateInstallState.markSession(this, sessionId)
                installer.openSession(sessionId).use { session ->
                    apk.inputStream().use { input ->
                        session.openWrite("update.apk", 0, apk.length()).use { output ->
                            input.copyTo(output)
                            session.fsync(output)
                        }
                    }
                    val statusIntent = Intent(this, UpdateInstallReceiver::class.java)
                    val mutableFlag = if (android.os.Build.VERSION.SDK_INT >= 31) PendingIntent.FLAG_MUTABLE else 0
                    val pendingIntent = PendingIntent.getBroadcast(
                        this,
                        sessionId,
                        statusIntent,
                        PendingIntent.FLAG_UPDATE_CURRENT or mutableFlag,
                    )
                    session.commit(pendingIntent.intentSender)
                    UpdateInstallState.markSessionCommitted(this)
                }
                ActiveInstallWriter.end()
                runOnUiThread { showWaitingView() }
            } catch (error: Throwable) {
                ActiveInstallWriter.end()
                if (createdSession >= 0) {
                    try {
                        packageManager.packageInstaller.abandonSession(createdSession)
                    } catch (_: Exception) {
                        // The system may already have consumed the failed session.
                    }
                }
                UpdateInstallState.clear(this)
                runOnUiThread {
                    Toast.makeText(this, error.message ?: "无法启动安装。", Toast.LENGTH_LONG).show()
                    finish()
                }
            }
        }.start()
    }

    private fun showPreparingView() {
        val density = resources.displayMetrics.density
        val text = TextView(this).apply {
            text = "正在准备安装更新…"
            gravity = Gravity.CENTER_VERTICAL
            setPadding((24 * density).toInt(), (20 * density).toInt(), (24 * density).toInt(), (20 * density).toInt())
            setCompoundDrawablesRelativeWithIntrinsicBounds(0, 0, android.R.drawable.ic_popup_sync, 0)
        }
        setContentView(text)
    }

    private fun showWaitingView() {
        if (isFinishing || isDestroyed) return
        val text = TextView(this).apply {
            text = "请在系统页面确认安装更新。"
            gravity = Gravity.CENTER
            val padding = (24 * resources.displayMetrics.density).toInt()
            setPadding(padding, padding, padding, padding)
        }
        setContentView(text)
    }

    private fun resumeCommittedSession(): Boolean {
        if (ActiveInstallWriter.isActive()) {
            showPreparingView()
            return true
        }
        val sessionId = UpdateInstallState.sessionId(this)
        if (sessionId < 0) return false
        val session = packageManager.packageInstaller.getSessionInfo(sessionId)
        if (session != null && UpdateInstallState.isSessionCommitted(this)) {
            showWaitingView()
            return true
        }
        if (session != null) {
            try {
                packageManager.packageInstaller.abandonSession(sessionId)
            } catch (_: Exception) {
                // The session disappeared between lookup and cleanup.
            }
        }
        UpdateInstallState.clearSession(this)
        return false
    }

    internal companion object {
        private const val EXTRA_APK = "apk"
        private const val EXTRA_BUILD = "build"
        internal const val EXTRA_INSTALL_STATUS = "install_status"
        internal const val EXTRA_INSTALL_MESSAGE = "install_message"
        private const val REQUEST_INSTALL_PERMISSION = 31
        private const val STATE_WAITING_FOR_PERMISSION = "waiting_for_permission"

        fun launch(activity: Activity, apk: File, build: Long) {
            activity.startActivity(Intent(activity, UpdateInstallActivity::class.java).apply {
                putExtra(EXTRA_APK, apk.absolutePath)
                putExtra(EXTRA_BUILD, build)
            })
        }

        fun report(context: Context, status: Int, message: String?) {
            context.startActivity(Intent(context, UpdateInstallActivity::class.java).apply {
                addFlags(Intent.FLAG_ACTIVITY_NEW_TASK or Intent.FLAG_ACTIVITY_SINGLE_TOP)
                putExtra(EXTRA_INSTALL_STATUS, status)
                putExtra(EXTRA_INSTALL_MESSAGE, message)
            })
        }
    }
}

private object ActiveInstallWriter {
    private val active = AtomicBoolean()

    fun begin(): Boolean = active.compareAndSet(false, true)
    fun end() = active.set(false)
    fun isActive(): Boolean = active.get()
}
