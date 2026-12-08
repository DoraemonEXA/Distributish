package dev.distributish.updater

import org.junit.Assert.assertEquals
import org.junit.Test

class InstallSessionRecoveryTest {
    @Test
    fun committedSessionWaitsForInstallerResult() {
        assertEquals(
            InstallSessionRecovery.WAIT_FOR_RESULT,
            installSessionRecovery(sessionExists = true, sessionCommitted = true, commitAttempted = true),
        )
    }

    @Test
    fun crashAtCommitBoundaryRecommitsUncommittedSession() {
        assertEquals(
            InstallSessionRecovery.RECOMMIT,
            installSessionRecovery(sessionExists = true, sessionCommitted = false, commitAttempted = true),
        )
    }

    @Test
    fun interruptedWriteRestartsInstallation() {
        assertEquals(
            InstallSessionRecovery.RESTART,
            installSessionRecovery(sessionExists = true, sessionCommitted = false, commitAttempted = false),
        )
    }

    @Test
    fun consumedSessionRestartsFromVerifiedApk() {
        assertEquals(
            InstallSessionRecovery.RESTART,
            installSessionRecovery(sessionExists = false, sessionCommitted = false, commitAttempted = true),
        )
    }

    @Test
    fun callbackUsesEmbeddedSessionIdentity() {
        assertEquals(42, resolveInstallCallbackSession(42, 42, -1))
    }

    @Test
    fun legacyCallbackFallsBackToPlatformSessionIdentity() {
        assertEquals(42, resolveInstallCallbackSession(42, -1, 42))
    }

    @Test
    fun staleCallbackCannotChangeCurrentInstall() {
        assertEquals(null, resolveInstallCallbackSession(42, 41, 41))
        assertEquals(null, resolveInstallCallbackSession(42, 41, 42))
        assertEquals(null, resolveInstallCallbackSession(42, 42, 41))
        assertEquals(null, resolveInstallCallbackSession(-1, -1, -1))
    }
}
