package dev.distributish.updater

import android.content.BroadcastReceiver
import android.content.Context
import android.content.Intent
import android.content.pm.PackageInstaller
import android.os.Build

internal class UpdateInstallReceiver : BroadcastReceiver() {
    override fun onReceive(context: Context, intent: Intent) {
        val expectedSessionId = UpdateInstallState.sessionId(context)
        val embeddedSessionId = intent.getIntExtra(UpdateInstallActivity.EXTRA_SESSION_ID, -1)
        val platformSessionId = intent.getIntExtra(PackageInstaller.EXTRA_SESSION_ID, -1)
        val sessionId = resolveInstallCallbackSession(
            expectedSessionId,
            embeddedSessionId,
            platformSessionId,
        ) ?: return
        val status = intent.getIntExtra(PackageInstaller.EXTRA_STATUS, PackageInstaller.STATUS_FAILURE)
        if (status == PackageInstaller.STATUS_PENDING_USER_ACTION) {
            pendingUserAction(context, sessionId, intent)
        } else if (UpdateInstallState.saveTerminalStatus(context, sessionId, status)) {
            InstallConfirmationIntentStore.clear(sessionId)
            UpdateInstallActivity.notifyStatusAvailable()
        }
    }

    @Suppress("DEPRECATION")
    private fun pendingUserAction(context: Context, sessionId: Int, status: Intent) {
        val confirmation = if (Build.VERSION.SDK_INT >= 33) {
            status.getParcelableExtra(Intent.EXTRA_INTENT, Intent::class.java)
        } else {
            status.getParcelableExtra(Intent.EXTRA_INTENT)
        }
        if (confirmation != null) {
            InstallConfirmationIntentStore.save(sessionId, confirmation)
            if (UpdateInstallState.markConfirmationPending(context, sessionId, confirmation)) {
                UpdateInstallActivity.notifyStatusAvailable()
            } else {
                InstallConfirmationIntentStore.clear(sessionId)
            }
        } else if (UpdateInstallState.saveTerminalStatus(context, sessionId, PackageInstaller.STATUS_FAILURE)) {
            UpdateInstallActivity.notifyStatusAvailable()
        }
    }
}
