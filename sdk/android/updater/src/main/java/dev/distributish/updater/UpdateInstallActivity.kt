package dev.distributish.updater

import android.app.Activity
import android.app.PendingIntent
import android.content.Intent
import android.content.ActivityNotFoundException
import android.content.pm.PackageInstaller
import android.net.Uri
import android.os.Build
import android.os.Bundle
import android.provider.Settings
import android.view.Gravity
import android.widget.TextView
import android.widget.Toast
import java.io.File
import java.lang.ref.WeakReference
import java.util.concurrent.atomic.AtomicBoolean

internal class UpdateInstallActivity : Activity() {
    private lateinit var apk: File
    private var build: Long = -1
    private var waitingForPermission = false
    private var permissionActivityStopped = false

    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        val requestedApk = intent.getStringExtra(EXTRA_APK)
        val requestedBuild = intent.getLongExtra(EXTRA_BUILD, -1)
        val pendingApk = UpdateInstallState.pendingApk(this)
        val pendingBuild = UpdateInstallState.pendingBuild(this)
        if (pendingApk == null || requestedApk != pendingApk.absolutePath || requestedBuild != pendingBuild) {
            finish()
            return
        }
        apk = pendingApk
        build = pendingBuild
        existingActivity = WeakReference(this)
        if (Build.VERSION.SDK_INT >= 33) {
            onBackInvokedDispatcher.registerOnBackInvokedCallback(
                android.window.OnBackInvokedDispatcher.PRIORITY_DEFAULT,
                ::deferInstall,
            )
        }
        waitingForPermission = savedInstanceState?.getBoolean(STATE_WAITING_FOR_PERMISSION) == true
        showPreparingView()
        if (consumeTerminalStatus()) return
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
        resumedActivity = WeakReference(this)
        if (consumePersistedStatus()) return
        if (waitingForPermission && permissionActivityStopped) handleInstallPermissionResult()
    }

    override fun onPause() {
        if (resumedActivity.get() === this) resumedActivity.clear()
        super.onPause()
    }

    override fun onDestroy() {
        if (existingActivity.get() === this) existingActivity.clear()
        super.onDestroy()
    }

    @Deprecated("Uses the platform back callback provided to activities on the supported API range.")
    override fun onBackPressed() = deferInstall()

    private fun deferInstall() {
        UpdateInstallState.markInstallDeferred(this)
        finish()
    }

    private fun consumePersistedStatus(): Boolean {
        if (consumeTerminalStatus()) return true
        if (UpdateInstallState.isInstallDeferred(this)) return false
        val confirmationSessionId = UpdateInstallState.confirmationSessionId(this)
        if (confirmationSessionId < 0) return false
        if (InstallConfirmationIntentStore.wasLaunched(confirmationSessionId)) return true
        val original = InstallConfirmationIntentStore.get(confirmationSessionId)
        val confirmation = original
            ?: UpdateInstallState.confirmationIntent(this, confirmationSessionId)
        if (confirmation != null) {
            try {
                startActivity(confirmation)
                InstallConfirmationIntentStore.markLaunched(confirmationSessionId)
                return true
            } catch (failure: RuntimeException) {
                if (failure !is ActivityNotFoundException && failure !is SecurityException) throw failure
                if (original != null) {
                    UpdateInstallState.endInstall(this)
                    Toast.makeText(this, R.string.distributish_update_confirmation_missing, Toast.LENGTH_LONG).show()
                    finish()
                    return true
                }
            }
        }
        restartAfterLostConfirmation(confirmationSessionId)
        return true
    }

    private fun restartAfterLostConfirmation(sessionId: Int) {
        InstallConfirmationIntentStore.clear(sessionId)
        try {
            packageManager.packageInstaller.abandonSession(sessionId)
        } catch (_: Exception) {
            // Committed sessions cannot always be abandoned.
        }
        UpdateInstallState.clearSession(this)
        showPreparingView()
        install()
    }

    private fun consumeTerminalStatus(): Boolean {
        val status = UpdateInstallState.terminalStatus(this) ?: return false
        if (status == PackageInstaller.STATUS_SUCCESS) {
            UpdateInstallState.finishCompletedUpdate(this)
        } else {
            if (status == PackageInstaller.STATUS_FAILURE_INVALID) apk.delete()
            UpdateInstallState.endInstall(this)
            Toast.makeText(this, R.string.distributish_update_install_failed, Toast.LENGTH_LONG).show()
        }
        finish()
        return true
    }

    @Deprecated("Uses the platform settings activity result on the API 26 minimum.")
    override fun onActivityResult(requestCode: Int, resultCode: Int, data: Intent?) {
        super.onActivityResult(requestCode, resultCode, data)
        if (requestCode != REQUEST_INSTALL_PERMISSION || !waitingForPermission) return
        handleInstallPermissionResult()
    }

    private fun handleInstallPermissionResult() {
        waitingForPermission = false
        permissionActivityStopped = false
        if (packageManager.canRequestPackageInstalls()) {
            install()
        } else {
            UpdateInstallState.endInstall(this)
            Toast.makeText(this, R.string.distributish_update_install_permission_denied, Toast.LENGTH_LONG).show()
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
            UpdateInstallState.endInstall(this)
            Toast.makeText(this, R.string.distributish_update_install_settings_missing, Toast.LENGTH_LONG).show()
            finish()
        }
    }

    private fun install(preparedSessionId: Int? = null) {
        if (!ActiveInstallWriter.begin()) {
            showPreparingView()
            return
        }
        Thread {
            val installer = packageManager.packageInstaller
            var sessionId = preparedSessionId ?: -1
            try {
                if (preparedSessionId == null) {
                    ApkIdentity.verifyOrDelete(this, apk, build)
                    val params = PackageInstaller.SessionParams(PackageInstaller.SessionParams.MODE_FULL_INSTALL).apply {
                        setAppPackageName(packageName)
                        setSize(apk.length())
                        if (Build.VERSION.SDK_INT >= 31) setRequireUserAction(PackageInstaller.SessionParams.USER_ACTION_REQUIRED)
                    }
                    sessionId = installer.createSession(params)
                    UpdateInstallState.markSession(this, sessionId)
                }
                installer.openSession(sessionId).use { session ->
                    if (preparedSessionId == null) writeApk(session)
                    val pendingIntent = statusPendingIntent(sessionId)
                    UpdateInstallState.markCommitAttempted(this)
                    session.commit(pendingIntent.intentSender)
                }
                runOnUiThread { showWaitingView() }
            } catch (_: Exception) {
                val committed = sessionId >= 0 && installer.getSessionInfo(sessionId)?.isSealed == true
                if (sessionId >= 0 && !committed) {
                    try {
                        installer.abandonSession(sessionId)
                    } catch (_: Exception) {
                        // The system may already have consumed the failed session.
                    }
                }
                if (!committed) UpdateInstallState.endInstall(this)
                runOnUiThread {
                    if (committed) {
                        showWaitingView()
                        return@runOnUiThread
                    }
                    Toast.makeText(
                        this,
                        R.string.distributish_update_install_start_failed,
                        Toast.LENGTH_LONG,
                    ).show()
                    finish()
                }
            } finally {
                ActiveInstallWriter.end()
            }
        }.start()
    }

    private fun writeApk(session: PackageInstaller.Session) {
        apk.inputStream().use { input ->
            session.openWrite("update.apk", 0, apk.length()).use { output ->
                input.copyTo(output)
                session.fsync(output)
            }
        }
    }

    private fun showPreparingView() {
        val density = resources.displayMetrics.density
        val text = TextView(this).apply {
            text = getString(R.string.distributish_update_install_preparing)
            gravity = Gravity.CENTER_VERTICAL
            setPadding((24 * density).toInt(), (20 * density).toInt(), (24 * density).toInt(), (20 * density).toInt())
            setCompoundDrawablesRelativeWithIntrinsicBounds(0, 0, android.R.drawable.ic_popup_sync, 0)
        }
        setContentView(text)
    }

    private fun showWaitingView() {
        if (isFinishing || isDestroyed) return
        val text = TextView(this).apply {
            text = getString(R.string.distributish_update_install_waiting)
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
        when (installSessionRecovery(
            sessionExists = session != null,
            // Android seals the session as soon as commit() is called.
            sessionCommitted = session?.isSealed == true,
            commitAttempted = UpdateInstallState.wasCommitAttempted(this),
        )) {
            InstallSessionRecovery.WAIT_FOR_RESULT -> {
                showWaitingView()
                return true
            }
            InstallSessionRecovery.RECOMMIT -> {
                install(preparedSessionId = sessionId)
                return true
            }
            InstallSessionRecovery.RESTART -> if (session != null) {
                try {
                    packageManager.packageInstaller.abandonSession(sessionId)
                } catch (_: Exception) {
                    // The session disappeared between lookup and cleanup.
                }
            }
        }
        UpdateInstallState.clearSession(this)
        return false
    }

    private fun statusPendingIntent(sessionId: Int): PendingIntent {
        val statusIntent = Intent(this, UpdateInstallReceiver::class.java).apply {
            putExtra(EXTRA_SESSION_ID, sessionId)
        }
        val mutableFlag = if (android.os.Build.VERSION.SDK_INT >= 31) PendingIntent.FLAG_MUTABLE else 0
        return PendingIntent.getBroadcast(
            this,
            sessionId,
            statusIntent,
            PendingIntent.FLAG_UPDATE_CURRENT or mutableFlag,
        )
    }

    internal companion object {
        private const val EXTRA_APK = "apk"
        private const val EXTRA_BUILD = "build"
        internal const val EXTRA_SESSION_ID = "dev.distributish.updater.session_id"
        private const val REQUEST_INSTALL_PERMISSION = 31
        private const val STATE_WAITING_FOR_PERMISSION = "waiting_for_permission"

        fun launch(activity: Activity, apk: File, build: Long) {
            activity.startActivity(Intent(activity, UpdateInstallActivity::class.java).apply {
                putExtra(EXTRA_APK, apk.absolutePath)
                putExtra(EXTRA_BUILD, build)
            })
        }

        fun notifyStatusAvailable() {
            resumedActivity.get()?.consumePersistedStatus()
        }

        fun isOpen(): Boolean = existingActivity.get()?.isActive() == true

        private var existingActivity = WeakReference<UpdateInstallActivity>(null)
        private var resumedActivity = WeakReference<UpdateInstallActivity>(null)
    }
}

private object ActiveInstallWriter {
    private val active = AtomicBoolean()

    fun begin(): Boolean = active.compareAndSet(false, true)
    fun end() = active.set(false)
    fun isActive(): Boolean = active.get()
}
