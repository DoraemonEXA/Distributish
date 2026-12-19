package dev.distributish.godot

import dev.distributish.updater.DistributishUpdater
import dev.distributish.updater.UpdateConfig
import dev.distributish.updater.UpdateCheckResult
import dev.distributish.updater.UpdateCheckWithParametersResult
import dev.distributish.updater.UpdateParameterValue
import dev.distributish.updater.UpdateTrigger
import org.godotengine.godot.Godot
import org.godotengine.godot.Dictionary
import org.godotengine.godot.plugin.GodotPlugin
import org.godotengine.godot.plugin.SignalInfo
import org.godotengine.godot.plugin.UsedByGodot
import java.net.URISyntaxException
import java.security.GeneralSecurityException

/**
 * Godot 4.7+ bridge for the Distributish Android APK updater.
 *
 * The game controls when checks run. The existing updater supplies the update,
 * download, and installation UI.
 */
public class DistributishUpdaterPlugin(godot: Godot) : GodotPlugin(godot) {
    private val configurationLock = Any()
    private var configuration: UpdateConfig? = null
    private var updater: DistributishUpdater? = null
    private var parameterCheckInProgress = false

    override fun getPluginName(): String = PLUGIN_NAME

    override fun getPluginSignals(): Set<SignalInfo> = setOf(CHECK_WITH_PARAMETERS_COMPLETED)

    /**
     * Initializes the updater for this process. Calling this again with the
     * same values is safe. A different configuration is rejected.
     */
    @UsedByGodot
    public fun configure(
        baseUrl: String,
        appId: String,
        channel: String,
        publicKeyPem: String,
    ): Boolean {
        if (baseUrl.isBlank() || appId.isBlank() || channel.isBlank() || publicKeyPem.isBlank()) {
            return false
        }

        val requestedConfiguration = UpdateConfig(
            baseUrl = baseUrl,
            appId = appId,
            publicKeyPem = publicKeyPem,
            channel = channel,
        )

        synchronized(configurationLock) {
            val currentConfiguration = configuration
            if (currentConfiguration != null) {
                return currentConfiguration == requestedConfiguration
            }

            val requestedUpdater = try {
                DistributishUpdater(getContext(), requestedConfiguration)
            } catch (_: IllegalArgumentException) {
                return false
            } catch (_: URISyntaxException) {
                return false
            } catch (_: GeneralSecurityException) {
                return false
            }

            configuration = requestedConfiguration
            updater = requestedUpdater
            return true
        }
    }

    /** Requests a check that observes the updater's automatic deferral window. */
    @UsedByGodot
    public fun checkAutomatically(): Boolean = check(UpdateTrigger.AUTOMATIC)

    /** Requests a user-initiated check, including the updater's result UI. */
    @UsedByGodot
    public fun checkManually(): Boolean = check(UpdateTrigger.MANUAL)

    /** Starts a silent check and emits check_with_parameters_completed on completion. */
    @UsedByGodot
    public fun checkWithParameters(): Boolean {
        val currentUpdater = synchronized(configurationLock) {
            val configuredUpdater = updater ?: return false
            if (parameterCheckInProgress) return true
            parameterCheckInProgress = true
            configuredUpdater
        }
        try {
            currentUpdater.checkWithParameters { response ->
                synchronized(configurationLock) { parameterCheckInProgress = false }
                emitParameterCheck(response)
            }
        } catch (_: RuntimeException) {
            synchronized(configurationLock) { parameterCheckInProgress = false }
            return false
        }
        return true
    }

    private fun emitParameterCheck(response: UpdateCheckWithParametersResult) {
        val status: String
        val build: Long
        when (val result = response.result) {
            is UpdateCheckResult.Available -> {
                status = "update"
                build = result.offer.build
            }
            UpdateCheckResult.NoUpdate -> {
                status = "no_update"
                build = -1L
            }
            is UpdateCheckResult.Failed -> {
                status = "failed"
                build = -1L
            }
        }
        val parameters = Dictionary()
        response.parameters.forEach { (name, value) ->
            parameters[name] = when (value) {
                is UpdateParameterValue.StringValue -> value.value
                is UpdateParameterValue.LongValue -> value.value
                is UpdateParameterValue.BooleanValue -> value.value
            }
        }
        emitSignal(CHECK_WITH_PARAMETERS_COMPLETED, status, build, parameters)
    }

    private fun check(trigger: UpdateTrigger): Boolean {
        val currentUpdater = synchronized(configurationLock) { updater } ?: return false
        val currentActivity = getActivity() ?: return false
        currentUpdater.checkAndPrompt(currentActivity, trigger)
        return true
    }

    private companion object {
        const val PLUGIN_NAME = "DistributishApkUpdater"
        val CHECK_WITH_PARAMETERS_COMPLETED = SignalInfo(
            "check_with_parameters_completed",
            String::class.java,
            java.lang.Long::class.java,
            Dictionary::class.java,
        )
    }
}
