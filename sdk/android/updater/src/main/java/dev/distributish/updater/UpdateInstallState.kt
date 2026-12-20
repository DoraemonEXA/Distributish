package dev.distributish.updater

import android.annotation.SuppressLint
import android.content.Context
import android.content.Intent
import java.io.File

internal object UpdateInstallState {
    private const val PREFERENCES = "dev.distributish.updater.install"
    private const val PENDING_BUILD = "pending_build"
    private const val PENDING_APK = "pending_apk"
    private const val SESSION_ID = "session_id"
    private const val COMMIT_ATTEMPTED = "commit_attempted"
    private const val LEGACY_SESSION_COMMITTED = "session_committed"
    private const val CONFIRMATION_SESSION = "confirmation_session"
    private const val CONFIRMATION_INTENT_URI = "confirmation_intent_uri"
    private const val TERMINAL_STATUS = "terminal_status"
    private const val INSTALL_DEFERRED = "install_deferred"

    /** Reserves the application-wide install slot without replacing an existing update. */
    @SuppressLint("ApplySharedPref")
    fun tryMarkPending(context: Context, apk: File, build: Long): Boolean = synchronized(this) {
        val preferences = preferences(context)
        val currentApk = preferences.getString(PENDING_APK, null)
        val currentBuild = preferences.getLong(PENDING_BUILD, -1)
        if (currentApk != null) {
            return@synchronized currentApk == apk.absolutePath && currentBuild == build
        }
        preferences.edit()
            .putLong(PENDING_BUILD, build)
            .putString(PENDING_APK, apk.absolutePath)
            .remove(SESSION_ID)
            .remove(COMMIT_ATTEMPTED)
            .remove(LEGACY_SESSION_COMMITTED)
            .remove(CONFIRMATION_SESSION)
            .remove(CONFIRMATION_INTENT_URI)
            .remove(TERMINAL_STATUS)
            .remove(INSTALL_DEFERRED)
            .commit()
    }

    fun pendingApk(context: Context): File? = preferences(context)
        .getString(PENDING_APK, null)?.let(::File)

    fun pendingBuild(context: Context): Long = preferences(context).getLong(PENDING_BUILD, -1)

    fun hasPendingInstall(context: Context): Boolean = pendingApk(context) != null && pendingBuild(context) >= 0

    @SuppressLint("ApplySharedPref")
    fun markInstallDeferred(context: Context) {
        check(preferences(context).edit().putBoolean(INSTALL_DEFERRED, true).commit())
    }

    fun isInstallDeferred(context: Context): Boolean =
        preferences(context).getBoolean(INSTALL_DEFERRED, false)

    fun clearInstallDeferred(context: Context) {
        preferences(context).edit().remove(INSTALL_DEFERRED).apply()
    }

    fun finishCompletedUpdate(context: Context) {
        val preferences = context.getSharedPreferences(PREFERENCES, Context.MODE_PRIVATE)
        val pendingBuild = preferences.getLong(PENDING_BUILD, -1)
        if (pendingBuild < 0 || ApkIdentity.installedBuild(context) < pendingBuild) return
        preferences.getString(PENDING_APK, null)?.let(::File)?.delete()
        preferences.edit().clear().apply()
    }

    fun sessionId(context: Context): Int = preferences(context).getInt(SESSION_ID, -1)

    @SuppressLint("ApplySharedPref")
    fun markSession(context: Context, sessionId: Int) {
        check(preferences(context).edit()
            .putInt(SESSION_ID, sessionId)
            .putBoolean(COMMIT_ATTEMPTED, false)
            .remove(LEGACY_SESSION_COMMITTED)
            .remove(CONFIRMATION_SESSION)
            .remove(CONFIRMATION_INTENT_URI)
            .remove(TERMINAL_STATUS)
            .commit())
    }

    /** Must be durable before PackageInstaller.Session.commit is called. */
    @SuppressLint("ApplySharedPref")
    fun markCommitAttempted(context: Context) {
        check(preferences(context).edit().putBoolean(COMMIT_ATTEMPTED, true).commit())
    }

    fun wasCommitAttempted(context: Context): Boolean {
        val preferences = preferences(context)
        return preferences.getBoolean(COMMIT_ATTEMPTED, false) ||
            preferences.getBoolean(LEGACY_SESSION_COMMITTED, false)
    }

    @SuppressLint("ApplySharedPref")
    fun markConfirmationPending(context: Context, sessionId: Int, confirmation: Intent): Boolean = synchronized(this) {
        if (!matchesSession(context, sessionId)) return@synchronized false
        val editor = preferences(context).edit().putInt(CONFIRMATION_SESSION, sessionId)
        val fallback = serializeConfirmationFallback(confirmation)
        if (fallback == null) editor.remove(CONFIRMATION_INTENT_URI)
        else editor.putString(CONFIRMATION_INTENT_URI, fallback)
        editor.commit()
    }

    fun confirmationSessionId(context: Context): Int =
        preferences(context).getInt(CONFIRMATION_SESSION, -1)

    fun confirmationIntent(context: Context, sessionId: Int): Intent? {
        val preferences = preferences(context)
        if (preferences.getInt(CONFIRMATION_SESSION, -1) != sessionId) return null
        val encoded = preferences.getString(CONFIRMATION_INTENT_URI, null) ?: return null
        return try {
            Intent.parseUri(encoded, Intent.URI_INTENT_SCHEME)
        } catch (_: Exception) {
            null
        }
    }

    @SuppressLint("ApplySharedPref")
    fun saveTerminalStatus(context: Context, sessionId: Int, status: Int): Boolean = synchronized(this) {
        if (!matchesSession(context, sessionId)) return@synchronized false
        preferences(context).edit()
            .putInt(TERMINAL_STATUS, status)
            .remove(CONFIRMATION_SESSION)
            .remove(CONFIRMATION_INTENT_URI)
            .commit()
    }

    fun terminalStatus(context: Context): Int? = synchronized(this) {
        val preferences = preferences(context)
        if (!preferences.contains(TERMINAL_STATUS)) return@synchronized null
        preferences.getInt(TERMINAL_STATUS, Int.MIN_VALUE)
    }

    fun matchesSession(context: Context, receivedSessionId: Int): Boolean =
        receivedSessionId >= 0 && sessionId(context) == receivedSessionId

    fun clearSession(context: Context) {
        preferences(context).edit()
            .remove(SESSION_ID)
            .remove(COMMIT_ATTEMPTED)
            .remove(LEGACY_SESSION_COMMITTED)
            .remove(CONFIRMATION_SESSION)
            .remove(CONFIRMATION_INTENT_URI)
            .remove(TERMINAL_STATUS)
            .apply()
    }

    /** Release the install slot. A cancelled attempt does not invalidate the downloaded APK. */
    fun endInstall(context: Context) = synchronized(this) {
        val preferences = preferences(context)
        val sessionId = preferences.getInt(SESSION_ID, -1)
        if (sessionId >= 0) {
            InstallConfirmationIntentStore.clear(sessionId)
            try {
                context.packageManager.packageInstaller.abandonSession(sessionId)
            } catch (_: Exception) {
                // A committed or already completed session can no longer be abandoned.
            }
        }
        preferences.edit().clear().apply()
    }

    private fun preferences(context: Context) =
        context.getSharedPreferences(PREFERENCES, Context.MODE_PRIVATE)
}
