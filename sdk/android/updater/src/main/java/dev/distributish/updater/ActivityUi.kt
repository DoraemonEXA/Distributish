package dev.distributish.updater

import android.app.Activity
import android.app.AlertDialog
import android.app.Application
import android.os.Bundle
import java.lang.ref.WeakReference
import java.util.concurrent.atomic.AtomicBoolean

internal object UpdateActivityCoordinator : Application.ActivityLifecycleCallbacks {
    private val registered = AtomicBoolean()
    private var resumedActivity = WeakReference<Activity>(null)
    private var launchingInstaller = false

    fun register(application: Application) {
        if (registered.compareAndSet(false, true)) {
            application.registerActivityLifecycleCallbacks(this)
        }
    }

    fun observeIfResumed(activity: Activity) {
        if (activity.isActive() && activity.hasWindowFocus() && activity.window.decorView.isAttachedToWindow) {
            resumedActivity = WeakReference(activity)
        }
    }

    fun continuePendingInstall(force: Boolean = false) {
        val activity = currentActivity() ?: return
        // Bringing the singleTask installer forward clears the system confirmation above it.
        // A restored host can transiently resume while Android is restoring that same task.
        if (launchingInstaller || (!force && UpdateInstallActivity.isOpen())) return
        val apk = UpdateInstallState.pendingApk(activity) ?: return
        val build = UpdateInstallState.pendingBuild(activity)
        if (build < 0) return
        if (!force && UpdateInstallState.isInstallDeferred(activity)) return
        if (force) {
            UpdateInstallState.clearInstallDeferred(activity)
            InstallConfirmationIntentStore.allowRetry(UpdateInstallState.sessionId(activity))
        }
        UpdateInstallActivity.launch(activity, apk, build)
        launchingInstaller = true
    }

    fun currentActivity(): Activity? = resumedActivity.get()?.takeIf {
        it !is UpdateInstallActivity && it.isActive()
    }

    override fun onActivityResumed(activity: Activity) {
        resumedActivity = WeakReference(activity)
        if (activity is UpdateInstallActivity) {
            launchingInstaller = false
        } else {
            UpdateDownloadUi.onActivityResumed(activity)
            continuePendingInstall()
        }
    }

    override fun onActivityPaused(activity: Activity) {
        if (resumedActivity.get() === activity) resumedActivity.clear()
    }

    override fun onActivityDestroyed(activity: Activity) {
        if (activity is UpdateInstallActivity) launchingInstaller = false
        if (resumedActivity.get() === activity) resumedActivity.clear()
    }

    override fun onActivityCreated(activity: Activity, savedInstanceState: Bundle?) = Unit
    override fun onActivityStarted(activity: Activity) = Unit
    override fun onActivityStopped(activity: Activity) = Unit
    override fun onActivitySaveInstanceState(activity: Activity, outState: Bundle) = Unit
}

internal fun AlertDialog.showOwnedBy(activity: Activity, onDismiss: () -> Unit = {}): Boolean {
    val application = activity.application
    val callbacks = object : Application.ActivityLifecycleCallbacks {
        override fun onActivityDestroyed(destroyed: Activity) {
            if (destroyed === activity) dismiss()
        }

        override fun onActivityCreated(created: Activity, savedInstanceState: Bundle?) = Unit
        override fun onActivityStarted(started: Activity) = Unit
        override fun onActivityResumed(resumed: Activity) = Unit
        override fun onActivityPaused(paused: Activity) = Unit
        override fun onActivityStopped(stopped: Activity) = Unit
        override fun onActivitySaveInstanceState(saved: Activity, outState: Bundle) = Unit
    }
    setOnDismissListener {
        application.unregisterActivityLifecycleCallbacks(callbacks)
        onDismiss()
    }
    application.registerActivityLifecycleCallbacks(callbacks)
    try {
        show()
        return true
    } catch (_: RuntimeException) {
        application.unregisterActivityLifecycleCallbacks(callbacks)
        onDismiss()
        return false
    }
}

internal fun Activity.isActive(): Boolean = !isFinishing && !isDestroyed
