package dev.distributish.updater

import android.app.Activity
import android.app.AlertDialog
import android.content.Context
import android.view.ViewGroup
import android.widget.LinearLayout
import android.widget.ProgressBar
import android.widget.TextView
import android.os.Handler
import android.os.Looper
import java.io.File
import java.util.concurrent.Executors
import java.util.concurrent.atomic.AtomicBoolean

public data class UpdateConfig(
    val baseUrl: String,
    val appId: String,
    val publicKeyPem: String,
    val channel: String = "stable",
)

public enum class UpdateTrigger {
    AUTOMATIC,
    MANUAL,
}

public sealed class UpdateCheckResult {
    public data class Available(val offer: UpdateOffer) : UpdateCheckResult()
    public object NoUpdate : UpdateCheckResult()
    public data class Failed(val error: Throwable) : UpdateCheckResult()
}

/**
 * Checks and installs APK releases published by a self-hosted Distributish server.
 *
 * All callbacks are invoked on the main thread. Reuse an instance for checks from the same host.
 */
public class DistributishUpdater(
    context: Context,
    private val config: UpdateConfig,
) {
    private val appContext = context.applicationContext
    private val protocol = UpdateProtocol(config)
    private val mainHandler = Handler(Looper.getMainLooper())
    private val preferences = appContext.getSharedPreferences(PREFERENCES, Context.MODE_PRIVATE)
    private val checkLock = Any()
    private var checkInProgress = false
    private val checkCallbacks = mutableListOf<(UpdateCheckResult) -> Unit>()
    private val promptVisible = AtomicBoolean()
    private val downloadInProgress = AtomicBoolean()

    init {
        UpdateInstallState.finishCompletedUpdate(appContext)
    }

    public fun check(callback: (UpdateCheckResult) -> Unit) {
        synchronized(checkLock) {
            checkCallbacks += callback
            if (checkInProgress) return
            checkInProgress = true
        }
        EXECUTOR.execute {
            val result = try {
                val installedBuild = ApkIdentity.installedBuild(appContext)
                protocol.check(installedBuild)?.let(UpdateCheckResult::Available)
                    ?: UpdateCheckResult.NoUpdate
            } catch (error: Throwable) {
                UpdateCheckResult.Failed(error)
            }
            mainHandler.post {
                val callbacks = synchronized(checkLock) {
                    checkInProgress = false
                    checkCallbacks.toList().also { checkCallbacks.clear() }
                }
                callbacks.forEach { it(result) }
            }
        }
    }

    public fun checkAndPrompt(
        activity: Activity,
        trigger: UpdateTrigger = UpdateTrigger.MANUAL,
        callback: (UpdateCheckResult) -> Unit = {},
    ) {
        check { result ->
            callback(result)
            if (activity.isFinishing || activity.isDestroyed) return@check
            when (result) {
                is UpdateCheckResult.Available -> {
                    if (trigger == UpdateTrigger.AUTOMATIC && isDeferred(result.offer.build)) return@check
                    showOffer(activity, result.offer)
                }
                UpdateCheckResult.NoUpdate -> if (trigger == UpdateTrigger.MANUAL) {
                    AlertDialog.Builder(activity)
                        .setTitle("检查更新")
                        .setMessage("当前已是最新版本。")
                        .setPositiveButton(android.R.string.ok, null)
                        .show()
                }
                is UpdateCheckResult.Failed -> if (trigger == UpdateTrigger.MANUAL) {
                    AlertDialog.Builder(activity)
                        .setTitle("无法检查更新")
                        .setMessage(result.error.message ?: "请检查网络连接后重试。")
                        .setPositiveButton("重试") { _, _ -> checkAndPrompt(activity, trigger, callback) }
                        .setNegativeButton(android.R.string.cancel, null)
                        .show()
                }
            }
        }
    }

    private fun showOffer(activity: Activity, offer: UpdateOffer) {
        if (!promptVisible.compareAndSet(false, true)) return
        val dialog = AlertDialog.Builder(activity)
            .setTitle("发现新版本")
            .setMessage("构建 ${offer.build} 已可安装（${formatSize(offer.length)}）。")
            .setPositiveButton("下载更新") { _, _ -> downloadAndInstall(activity, offer) }
            .setNegativeButton("稍后") { _, _ -> defer(offer.build) }
            .create()
        dialog.setOnDismissListener { promptVisible.set(false) }
        dialog.show()
    }

    private fun downloadAndInstall(activity: Activity, offer: UpdateOffer) {
        if (!downloadInProgress.compareAndSet(false, true)) return
        val progress = DownloadProgressDialog(activity).also { it.show() }
        EXECUTOR.execute {
            try {
                val directory = File(appContext.filesDir, UPDATE_DIRECTORY)
                var lastProgressAt = 0L
                var lastPercent = -1
                val apk = protocol.download(offer, directory) { downloaded, total ->
                    val percent = if (total > 0) ((downloaded * 100) / total).toInt() else 0
                    val now = android.os.SystemClock.elapsedRealtime()
                    if (percent != lastPercent && (percent >= 100 || now - lastProgressAt >= 250)) {
                        lastPercent = percent
                        lastProgressAt = now
                        mainHandler.post {
                            if (activity.isActive() && progress.isShowing) progress.update(percent)
                        }
                    }
                }
                try {
                    ApkIdentity.verifyCandidate(appContext, apk, offer.build)
                } catch (invalid: UpdateException) {
                    apk.delete()
                    throw invalid
                }
                mainHandler.post {
                    downloadInProgress.set(false)
                    if (activity.isActive() && progress.isShowing) progress.dismiss()
                    if (activity.isActive()) {
                        UpdateInstallState.markPending(appContext, apk, offer.build)
                        UpdateInstallActivity.launch(activity, apk, offer.build)
                    }
                }
            } catch (error: Throwable) {
                mainHandler.post {
                    downloadInProgress.set(false)
                    if (activity.isActive() && progress.isShowing) progress.dismiss()
                    if (activity.isActive()) {
                        AlertDialog.Builder(activity)
                            .setTitle("无法安装更新")
                            .setMessage(error.message ?: "下载的安装包未通过验证。")
                            .setPositiveButton("重新检查") { _, _ -> checkAndPrompt(activity, UpdateTrigger.MANUAL) }
                            .setNegativeButton(android.R.string.cancel, null)
                            .show()
                    }
                }
            }
        }
    }

    private fun isDeferred(build: Long): Boolean {
        return preferences.getLong(DEFERRED_BUILD, -1) == build &&
            System.currentTimeMillis() - preferences.getLong(DEFERRED_AT, 0) < DEFER_DURATION_MS
    }

    private fun defer(build: Long) {
        preferences.edit().putLong(DEFERRED_BUILD, build)
            .putLong(DEFERRED_AT, System.currentTimeMillis()).apply()
    }

    private fun formatSize(bytes: Long): String = when {
        bytes >= 1024 * 1024 -> "%.1f MiB".format(bytes / (1024.0 * 1024.0))
        bytes >= 1024 -> "%.1f KiB".format(bytes / 1024.0)
        else -> "$bytes B"
    }

    private fun Activity.isActive(): Boolean = !isFinishing && !isDestroyed

    private companion object {
        const val PREFERENCES = "dev.distributish.updater"
        const val UPDATE_DIRECTORY = "distributish-updates"
        const val DEFERRED_BUILD = "deferred_build"
        const val DEFERRED_AT = "deferred_at"
        const val DEFER_DURATION_MS = 24L * 60 * 60 * 1000
        val EXECUTOR = Executors.newCachedThreadPool()
    }
}

private class DownloadProgressDialog(activity: Activity) {
    private val bar = ProgressBar(activity, null, android.R.attr.progressBarStyleHorizontal).apply {
        max = 100
        layoutParams = LinearLayout.LayoutParams(ViewGroup.LayoutParams.MATCH_PARENT, ViewGroup.LayoutParams.WRAP_CONTENT)
    }
    private val label = TextView(activity).apply { text = "0%" }
    private val dialog = AlertDialog.Builder(activity)
        .setTitle("正在下载更新")
        .setView(LinearLayout(activity).apply {
            orientation = LinearLayout.VERTICAL
            val padding = (24 * resources.displayMetrics.density).toInt()
            setPadding(padding, padding / 2, padding, padding / 2)
            addView(bar)
            addView(label)
        })
        .setCancelable(false)
        .create()

    val isShowing: Boolean get() = dialog.isShowing

    fun show() = dialog.show()

    fun update(percent: Int) {
        val value = percent.coerceIn(0, 100)
        bar.progress = value
        label.text = "$value%"
    }

    fun dismiss() = dialog.dismiss()
}
