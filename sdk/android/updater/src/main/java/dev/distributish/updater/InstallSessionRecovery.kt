package dev.distributish.updater

internal enum class InstallSessionRecovery {
    WAIT_FOR_RESULT,
    RECOMMIT,
    RESTART,
}

internal fun installSessionRecovery(
    sessionExists: Boolean,
    sessionCommitted: Boolean,
    commitAttempted: Boolean,
): InstallSessionRecovery = when {
    sessionExists && sessionCommitted -> InstallSessionRecovery.WAIT_FOR_RESULT
    sessionExists && commitAttempted -> InstallSessionRecovery.RECOMMIT
    else -> InstallSessionRecovery.RESTART
}

internal fun resolveInstallCallbackSession(
    expectedSessionId: Int,
    embeddedSessionId: Int,
    platformSessionId: Int,
): Int? {
    if (embeddedSessionId >= 0 && platformSessionId >= 0 && embeddedSessionId != platformSessionId) return null
    val receivedId = if (embeddedSessionId >= 0) embeddedSessionId else platformSessionId
    return receivedId.takeIf { it >= 0 && it == expectedSessionId }
}
