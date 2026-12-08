package dev.distributish.updater

import android.content.Context
import android.annotation.SuppressLint
import java.io.File

internal object UpdateInstallState {
    private const val PREFERENCES = "dev.distributish.updater.install"
    private const val PENDING_BUILD = "pending_build"
    private const val PENDING_APK = "pending_apk"
    private const val SESSION_ID = "session_id"
    private const val SESSION_COMMITTED = "session_committed"

    fun markPending(context: Context, apk: File, build: Long) {
        context.getSharedPreferences(PREFERENCES, Context.MODE_PRIVATE).edit()
            .putLong(PENDING_BUILD, build)
            .putString(PENDING_APK, apk.absolutePath)
            .remove(SESSION_ID)
            .remove(SESSION_COMMITTED)
            .apply()
    }

    fun finishCompletedUpdate(context: Context) {
        val preferences = context.getSharedPreferences(PREFERENCES, Context.MODE_PRIVATE)
        val pendingBuild = preferences.getLong(PENDING_BUILD, -1)
        if (pendingBuild < 0 || ApkIdentity.installedBuild(context) < pendingBuild) return
        preferences.getString(PENDING_APK, null)?.let(::File)?.delete()
        preferences.edit().clear().apply()
    }

    fun sessionId(context: Context): Int = context
        .getSharedPreferences(PREFERENCES, Context.MODE_PRIVATE).getInt(SESSION_ID, -1)

    fun markSession(context: Context, sessionId: Int) {
        context.getSharedPreferences(PREFERENCES, Context.MODE_PRIVATE).edit()
            .putInt(SESSION_ID, sessionId).putBoolean(SESSION_COMMITTED, false).apply()
    }

    @SuppressLint("ApplySharedPref")
    fun markSessionCommitted(context: Context) {
        context.getSharedPreferences(PREFERENCES, Context.MODE_PRIVATE).edit()
            .putBoolean(SESSION_COMMITTED, true).commit()
    }

    fun isSessionCommitted(context: Context): Boolean = context
        .getSharedPreferences(PREFERENCES, Context.MODE_PRIVATE).getBoolean(SESSION_COMMITTED, false)

    fun clearSession(context: Context) {
        context.getSharedPreferences(PREFERENCES, Context.MODE_PRIVATE).edit()
            .remove(SESSION_ID).remove(SESSION_COMMITTED).apply()
    }

    fun clear(context: Context) {
        val preferences = context.getSharedPreferences(PREFERENCES, Context.MODE_PRIVATE)
        val sessionId = preferences.getInt(SESSION_ID, -1)
        if (sessionId >= 0) {
            try {
                context.packageManager.packageInstaller.abandonSession(sessionId)
            } catch (_: Exception) {
                // A committed or already completed session can no longer be abandoned.
            }
        }
        preferences.getString(PENDING_APK, null)?.let(::File)?.delete()
        preferences.edit().clear().apply()
    }
}
