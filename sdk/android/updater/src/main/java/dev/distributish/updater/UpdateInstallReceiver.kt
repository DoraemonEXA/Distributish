package dev.distributish.updater

import android.content.BroadcastReceiver
import android.content.Context
import android.content.Intent
import android.content.pm.PackageInstaller
import android.os.Build
import android.widget.Toast

internal class UpdateInstallReceiver : BroadcastReceiver() {
    override fun onReceive(context: Context, intent: Intent) {
        when (intent.getIntExtra(PackageInstaller.EXTRA_STATUS, PackageInstaller.STATUS_FAILURE)) {
            PackageInstaller.STATUS_PENDING_USER_ACTION -> pendingUserAction(context, intent)
            PackageInstaller.STATUS_SUCCESS -> UpdateInstallActivity.report(
                context,
                PackageInstaller.STATUS_SUCCESS,
                null,
            )
            else -> {
                val message = intent.getStringExtra(PackageInstaller.EXTRA_STATUS_MESSAGE)
                    ?: "安装被取消或失败。"
                UpdateInstallActivity.report(
                    context,
                    intent.getIntExtra(PackageInstaller.EXTRA_STATUS, PackageInstaller.STATUS_FAILURE),
                    message,
                )
            }
        }
    }

    @Suppress("DEPRECATION")
    private fun pendingUserAction(context: Context, status: Intent) {
        val confirmation = if (Build.VERSION.SDK_INT >= 33) {
            status.getParcelableExtra(Intent.EXTRA_INTENT, Intent::class.java)
        } else {
            status.getParcelableExtra(Intent.EXTRA_INTENT)
        }
        confirmation?.addFlags(Intent.FLAG_ACTIVITY_NEW_TASK)
        if (confirmation != null) {
            context.startActivity(confirmation)
        } else {
            UpdateInstallState.clear(context)
            Toast.makeText(context, "系统未返回安装确认页面。", Toast.LENGTH_LONG).show()
        }
    }
}
