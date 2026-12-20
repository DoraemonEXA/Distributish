package dev.distributish.updater

import android.app.Activity
import android.app.AlertDialog
import android.app.Application
import android.content.Context
import android.os.Handler
import android.os.Looper
import android.text.format.Formatter
import android.view.View
import android.view.ViewGroup
import android.widget.LinearLayout
import android.widget.ProgressBar
import android.widget.TextView
import java.io.File
import java.lang.ref.WeakReference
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
    private val checkCallbacks = mutableListOf<(UpdateCheckWithParametersResult) -> Unit>()

    init {
        UpdateInstallState.finishCompletedUpdate(appContext)
        UpdateActivityCoordinator.register(appContext as Application)
    }

    public fun check(callback: (UpdateCheckResult) -> Unit) {
        checkWithParameters { callback(it.result) }
    }

    /**
     * Checks for an update and returns the optional application-defined discovery parameters.
     * Parameters are not interpreted by the SDK and are not covered by the manifest signature.
     */
    public fun checkWithParameters(callback: (UpdateCheckWithParametersResult) -> Unit) {
        synchronized(checkLock) {
            checkCallbacks += callback
            if (checkInProgress) return
            checkInProgress = true
        }
        EXECUTOR.execute {
            val result = try {
                val installedBuild = ApkIdentity.installedBuild(appContext)
                // These builds cannot be active offers, even when discovery is offline.
                pruneDownloads(throughBuild = installedBuild)
                val response = protocol.checkWithParameters(installedBuild)
                pruneDownloads(response.offer)
                val checkResult = response.offer?.let(UpdateCheckResult::Available) ?: UpdateCheckResult.NoUpdate
                UpdateCheckWithParametersResult(checkResult, response.parameters)
            } catch (error: Throwable) {
                UpdateCheckWithParametersResult(UpdateCheckResult.Failed(error), emptyMap())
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
            if (isDownloadInProgress() || UpdateInstallState.hasPendingInstall(appContext)) return@check
            when (result) {
                is UpdateCheckResult.Available -> {
                    if (trigger == UpdateTrigger.AUTOMATIC && isDeferred(result.offer.build)) return@check
                    prepareOffer(result.offer)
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

    private fun prepareOffer(offer: UpdateOffer) {
        if (!PROMPT_VISIBLE.compareAndSet(false, true)) return
        EXECUTOR.execute {
            val action = protocol.downloadAction(offer, File(appContext.filesDir, UPDATE_DIRECTORY))
            mainHandler.post {
                val host = UpdateActivityCoordinator.currentActivity()
                if (host == null || isDownloadInProgress() || UpdateInstallState.hasPendingInstall(appContext)) {
                    PROMPT_VISIBLE.set(false)
                    return@post
                }
                showOffer(host, offer, action)
            }
        }
    }

    private fun showOffer(activity: Activity, offer: UpdateOffer, action: DownloadAction) {
        val button = when (action) {
            DownloadAction.DOWNLOAD -> R.string.distributish_update_download
            DownloadAction.RESUME -> R.string.distributish_update_resume
            DownloadAction.INSTALL -> R.string.distributish_update_install
        }
        val dialog = AlertDialog.Builder(activity)
            .setTitle(R.string.distributish_update_available_title)
            .setMessage(activity.getString(
                R.string.distributish_update_available_message,
                offer.build,
                Formatter.formatShortFileSize(activity, offer.length),
            ))
            .setPositiveButton(button) { _, _ ->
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
        val directory = File(appContext.filesDir, UPDATE_DIRECTORY)
        if (!reserveDownload(protocol.downloadFiles(offer, directory))) return false
        if (!UpdateDownloadUi.start(activity)) {
            releaseDownload()
            return false
        }
        EXECUTOR.execute {
            try {
                var lastPercent = -1
                val apk = protocol.download(offer, directory) { downloaded, total ->
                    val percent = (downloaded * 100.0 / total).toInt()
                    if (percent != lastPercent) {
                        lastPercent = percent
                        mainHandler.post { UpdateDownloadUi.update(percent) }
                    }
                }
                ApkIdentity.verifyOrDelete(appContext, apk, offer.build)
                val reserved = UpdateInstallState.tryMarkPending(appContext, apk, offer.build)
                if (!reserved) throw UpdateException("Could not reserve the update for installation")
                mainHandler.post {
                    releaseDownload()
                    UpdateDownloadUi.finish()
                    UpdateActivityCoordinator.continuePendingInstall()
                }
            } catch (error: Throwable) {
                mainHandler.post {
                    releaseDownload()
                    UpdateDownloadUi.finish()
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

    private fun pruneDownloads(
        currentOffer: UpdateOffer? = null,
        throughBuild: Long = Long.MAX_VALUE,
    ) = synchronized(DOWNLOAD_STATE_LOCK) {
        val directory = File(appContext.filesDir, UPDATE_DIRECTORY)
        val preserved = buildList {
            currentOffer?.let { addAll(protocol.downloadFiles(it, directory)) }
            ACTIVE_DOWNLOAD_FILES?.let(::addAll)
            UpdateInstallState.pendingApk(appContext)?.let(::add)
        }
        protocol.pruneDownloads(directory, preserved, throughBuild)
    }

    private fun reserveDownload(files: List<File>): Boolean = synchronized(DOWNLOAD_STATE_LOCK) {
        if (ACTIVE_DOWNLOAD_FILES != null) return@synchronized false
        ACTIVE_DOWNLOAD_FILES = files
        true
    }

    private fun isDownloadInProgress(): Boolean = synchronized(DOWNLOAD_STATE_LOCK) {
        ACTIVE_DOWNLOAD_FILES != null
    }

    private fun releaseDownload() = synchronized(DOWNLOAD_STATE_LOCK) {
        ACTIVE_DOWNLOAD_FILES = null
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
        val DOWNLOAD_STATE_LOCK = Any()
        var ACTIVE_DOWNLOAD_FILES: List<File>? = null
    }
}

internal object UpdateDownloadUi {
    private var active = false
    // No transfer progress while inspecting a cached file or verifying a completed download.
    private var percent: Int? = null
    private var dialog = WeakReference<DownloadProgressDialog>(null)

    fun start(activity: Activity): Boolean {
        active = true
        percent = null
        if (bind(activity)) return true
        active = false
        return false
    }

    fun onActivityResumed(activity: Activity) {
        if (active) bind(activity)
    }

    fun update(percent: Int) {
        this.percent = percent.takeIf { it in 0..99 }
        dialog.get()?.takeIf { it.isShowing }?.update(this.percent)
    }

    fun finish() {
        active = false
        dialog.get()?.dismiss()
        dialog.clear()
    }

    private fun bind(activity: Activity): Boolean {
        if (!activity.isActive()) return false
        dialog.get()?.let {
            if (it.isOwnedBy(activity) && it.isShowing) return true
            it.dismiss()
        }
        val replacement = DownloadProgressDialog(activity)
        replacement.update(percent)
        dialog = WeakReference(replacement)
        if (replacement.show { if (dialog.get() === replacement) dialog.clear() }) return true
        if (dialog.get() === replacement) dialog.clear()
        return false
    }
}

private class DownloadProgressDialog(private val activity: Activity) {
    private val bar = ProgressBar(activity, null, android.R.attr.progressBarStyleHorizontal).apply {
        max = 100
        layoutParams = LinearLayout.LayoutParams(ViewGroup.LayoutParams.MATCH_PARENT, ViewGroup.LayoutParams.WRAP_CONTENT)
    }
    private val label = TextView(activity)
    private val dialog = AlertDialog.Builder(activity)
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

    fun isOwnedBy(activity: Activity): Boolean = this.activity === activity

    fun show(onDismiss: () -> Unit): Boolean = dialog.showOwnedBy(activity, onDismiss)

    fun update(percent: Int?) {
        if (percent == null) {
            dialog.setTitle(R.string.distributish_update_install_preparing)
            bar.isIndeterminate = true
            label.visibility = View.GONE
        } else {
            dialog.setTitle(R.string.distributish_update_downloading_title)
            bar.isIndeterminate = false
            bar.progress = percent
            label.visibility = View.VISIBLE
            label.text = label.context.getString(R.string.distributish_update_progress, percent)
        }
    }

    fun dismiss() {
        if (dialog.isShowing) dialog.dismiss()
    }
}
