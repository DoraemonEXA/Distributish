package dev.distributish.updater

import android.content.Intent

internal object InstallConfirmationIntentStore {
    private var sessionId = -1
    private var confirmation: Intent? = null
    private var launchedSessionId = -1

    @Synchronized
    fun save(sessionId: Int, confirmation: Intent) {
        this.sessionId = sessionId
        this.confirmation = Intent(confirmation)
        launchedSessionId = -1
    }

    @Synchronized
    fun get(sessionId: Int): Intent? =
        confirmation?.takeIf { this.sessionId == sessionId }?.let(::Intent)

    @Synchronized
    fun markLaunched(sessionId: Int) {
        launchedSessionId = sessionId
    }

    @Synchronized
    fun wasLaunched(sessionId: Int): Boolean = launchedSessionId == sessionId

    @Synchronized
    fun allowRetry(sessionId: Int) {
        if (launchedSessionId == sessionId) launchedSessionId = -1
    }

    @Synchronized
    fun clear(sessionId: Int) {
        if (launchedSessionId == sessionId) launchedSessionId = -1
        if (this.sessionId != sessionId) return
        this.sessionId = -1
        confirmation = null
    }
}

@Suppress("DEPRECATION")
internal fun serializeConfirmationFallback(confirmation: Intent): String? {
    if (confirmation.clipData != null) return null
    val extras = try {
        confirmation.extras
    } catch (_: RuntimeException) {
        return null
    }
    if (extras != null && extras.keySet().any { !isSupportedConfirmationExtra(extras.get(it)) }) return null
    return try {
        val encoded = confirmation.toUri(Intent.URI_INTENT_SCHEME)
        val recovered = Intent.parseUri(encoded, Intent.URI_INTENT_SCHEME)
        if (!confirmation.filterEquals(recovered) || confirmation.flags != recovered.flags) return null
        val recoveredExtras = recovered.extras
        if (extras?.keySet() != recoveredExtras?.keySet()) return null
        if (extras != null && extras.keySet().any { extras.get(it) != recoveredExtras?.get(it) }) return null
        encoded
    } catch (_: Exception) {
        null
    }
}

private fun isSupportedConfirmationExtra(value: Any?): Boolean = when (value) {
    is Boolean, is Byte, is Char, is Short, is Int, is Long, is Float, is Double, is String -> true
    else -> false
}
