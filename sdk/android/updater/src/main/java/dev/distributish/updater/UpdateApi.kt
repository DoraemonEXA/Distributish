package dev.distributish.updater

import android.app.Activity
import android.app.AlertDialog
import android.app.Application
import android.content.Context
import android.text.format.Formatter
import android.view.ViewGroup
import android.widget.LinearLayout
import android.widget.ProgressBar
import android.widget.TextView
import android.os.Handler
import android.os.Looper
import java.io.File
import java.util.concurrent.Executors
import java.util.concurrent.atomic.AtomicBoolean
import java.util.concurrent.atomic.AtomicReference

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

    init {
        UpdateInstallState.finishCompletedUpdate(appContext)
        UpdateActivityCoordinator.register(appContext as Application)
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
                // These builds cannot be active offers, even when discovery is offline.
                protocol.pruneDownloads(
                    File(appContext.filesDir, UPDATE_DIRECTORY),
                    listOfNotNull(UpdateInstallState.pendingApk(appContext)),
                    throughBuild = installedBuild,
                )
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
        if (Looper.myLooper() != Looper.getMainLooper()) {
            mainHandler.post { checkAndPrompt(activity, trigger, callback) }
            return
        }
        UpdateActivityCoordinator.observeIfResumed(activity)
        if (UpdateInstallState.hasPendingInstall(appContext)) {
            UpdateActivityCoordinator.continuePendingInstall(force = trigger == UpdateTrigger.MANUAL)
        }
        check { result ->
            callback(result)
            val host = UpdateActivityCoordinator.currentActivity() ?: return@check
            if (UpdateInstallState.hasPendingInstall(appContext)) return@check
            when (result) {
                is UpdateCheckResult.Available -> {
                    if (trigger == UpdateTrigger.AUTOMATIC && isDeferred(result.offer.build)) return@check
                    showOffer(host, result.offer)
                }
                UpdateCheckResult.NoUpdate -> if (trigger == UpdateTrigger.MANUAL) {
                    AlertDialog.Builder(host)
                        .setTitle(R.string.distributish_update_current_title)
                        .setMessage(R.string.distributish_update_current_message)
                        .setPositiveButton(android.R.string.ok, null)
                        .create()
                        .showOwnedBy(host)
                }
                is UpdateCheckResult.Failed -> if (trigger == UpdateTrigger.MANUAL) {
                    AlertDialog.Builder(host)
                        .setTitle(R.string.distributish_update_check_failed_title)
                        .setMessage(failureMessage(
                            host,
                            R.string.distributish_update_check_failed_message,
                            result.error,
                        ))
                        .setPositiveButton(R.string.distributish_update_retry) { _, _ ->
                            checkAndPrompt(host, trigger, callback)
                        }
                        .setNegativeButton(android.R.string.cancel, null)
                        .create()
                        .showOwnedBy(host)
                }
            }
        }
    }

    private fun showOffer(activity: Activity, offer: UpdateOffer) {
        if (DOWNLOAD_IN_PROGRESS.get()) return
        if (!PROMPT_VISIBLE.compareAndSet(false, true)) return
        val dialog = AlertDialog.Builder(activity)
            .setTitle(R.string.distributish_update_available_title)
            .setMessage(activity.getString(
                R.string.distributish_update_available_message,
                offer.build,
                Formatter.formatShortFileSize(activity, offer.length),
            ))
            .setPositiveButton(R.string.distributish_update_download) { _, _ ->
                downloadAndInstall(activity, offer)
            }
            .setNegativeButton(R.string.distributish_update_later) { _, _ -> defer(offer.build) }
            .create()
        dialog.showOwnedBy(activity) { PROMPT_VISIBLE.set(false) }
    }

    /**
     * Downloads and installs an offer returned by [check].
     *
     * Returns false if the offer did not come from this updater, another update is already in
     * progress, or an install is pending. The transfer continues across Activity recreation.
     */
    public fun downloadAndInstall(activity: Activity, offer: UpdateOffer): Boolean {
        if (Looper.myLooper() != Looper.getMainLooper() || !activity.isActive()) return false
        if (!protocol.owns(offer)) return false
        UpdateActivityCoordinator.observeIfResumed(activity)
        if (UpdateActivityCoordinator.currentActivity() !== activity) return false
        if (UpdateInstallState.hasPendingInstall(appContext)) {
            UpdateActivityCoordinator.continuePendingInstall(force = true)
            return false
        }
        if (!DOWNLOAD_IN_PROGRESS.compareAndSet(false, true)) return false
        val directory = File(appContext.filesDir, UPDATE_DIRECTORY)
        val progress = DownloadProgressDialog(activity)
        val progressRef = AtomicReference(progress)
        if (!progress.show { progressRef.compareAndSet(progress, null) }) {
            progressRef.set(null)
            DOWNLOAD_IN_PROGRESS.set(false)
            return false
        }
        EXECUTOR.execute {
            try {
                pruneDownloads(offer)
                var lastProgressAt = 0L
                var lastPercent = -1
                val apk = protocol.download(offer, directory) { downloaded, total ->
                    val percent = if (total > 0) ((downloaded * 100) / total).toInt() else 0
                    val now = android.os.SystemClock.elapsedRealtime()
                    if (percent != lastPercent && (percent >= 100 || now - lastProgressAt >= 250)) {
                        lastPercent = percent
                        lastProgressAt = now
                        mainHandler.post {
                            progressRef.get()?.takeIf { it.isShowing }?.update(percent)
                        }
                    }
                }
                try {
                    ApkIdentity.verifyCandidate(appContext, apk, offer.build)
                } catch (invalid: UpdateException) {
                    apk.delete()
                    throw invalid
                }
                val reserved = UpdateInstallState.tryMarkPending(appContext, apk, offer.build)
                if (!reserved) throw UpdateException("Could not reserve the update for installation")
                pruneDownloads()
                mainHandler.post {
                    DOWNLOAD_IN_PROGRESS.set(false)
                    progressRef.getAndSet(null)?.dismiss()
                    UpdateActivityCoordinator.continuePendingInstall()
                }
            } catch (error: Throwable) {
                mainHandler.post {
                    DOWNLOAD_IN_PROGRESS.set(false)
                    progressRef.getAndSet(null)?.dismiss()
                    UpdateActivityCoordinator.currentActivity()?.let { host ->
                        AlertDialog.Builder(host)
                            .setTitle(R.string.distributish_update_install_failed_title)
                            .setMessage(failureMessage(
                                host,
                                R.string.distributish_update_install_failed_message,
                                error,
                            ))
                            .setPositiveButton(R.string.distributish_update_check_again) { _, _ ->
                                checkAndPrompt(host, UpdateTrigger.MANUAL)
                            }
                            .setNegativeButton(android.R.string.cancel, null)
                            .create()
                            .showOwnedBy(host)
                    }
                }
            }
        }
        return true
    }

    private fun isDeferred(build: Long): Boolean {
        return preferences.getLong(DEFERRED_BUILD, -1) == build &&
            System.currentTimeMillis() - preferences.getLong(DEFERRED_AT, 0) < DEFER_DURATION_MS
    }

    private fun defer(build: Long) {
        preferences.edit().putLong(DEFERRED_BUILD, build)
            .putLong(DEFERRED_AT, System.currentTimeMillis()).apply()
    }

    private fun pruneDownloads(activeOffer: UpdateOffer? = null) {
        // The application-wide download slot must be held so this preservation snapshot cannot
        // race another updater instance starting or completing a transfer.
        val directory = File(appContext.filesDir, UPDATE_DIRECTORY)
        val preserved = buildList {
            activeOffer?.let { addAll(protocol.downloadFiles(it, directory)) }
            UpdateInstallState.pendingApk(appContext)?.let(::add)
        }
        protocol.pruneDownloads(directory, preserved)
    }

    private fun failureMessage(activity: Activity, messageId: Int, error: Throwable): String {
        val failure = error as? UpdateException
        val message = activity.getString(failure?.messageResource ?: messageId)
        val status = failure?.httpStatus ?: return message
        return activity.getString(R.string.distributish_update_error_with_http_status, message, status)
    }

    private companion object {
        const val PREFERENCES = "dev.distributish.updater"
        const val UPDATE_DIRECTORY = "distributish-updates"
        const val DEFERRED_BUILD = "deferred_build"
        const val DEFERRED_AT = "deferred_at"
        const val DEFER_DURATION_MS = 24L * 60 * 60 * 1000
        val EXECUTOR = Executors.newCachedThreadPool()
        val PROMPT_VISIBLE = AtomicBoolean()
        val DOWNLOAD_IN_PROGRESS = AtomicBoolean()
    }
}

private class DownloadProgressDialog(private val activity: Activity) {
    private val bar = ProgressBar(activity, null, android.R.attr.progressBarStyleHorizontal).apply {
        max = 100
        layoutParams = LinearLayout.LayoutParams(ViewGroup.LayoutParams.MATCH_PARENT, ViewGroup.LayoutParams.WRAP_CONTENT)
    }
    private val label = TextView(activity).apply {
        text = activity.getString(R.string.distributish_update_progress, 0)
    }
    private val dialog = AlertDialog.Builder(activity)
        .setTitle(R.string.distributish_update_downloading_title)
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

    fun show(onDismiss: () -> Unit): Boolean = dialog.showOwnedBy(activity, onDismiss)

    fun update(percent: Int) {
        val value = percent.coerceIn(0, 100)
        bar.progress = value
        label.text = label.context.getString(R.string.distributish_update_progress, value)
    }

    fun dismiss() {
        if (dialog.isShowing) dialog.dismiss()
    }
}
