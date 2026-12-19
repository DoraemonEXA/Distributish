package dev.distributish.updater

/** A value supplied with an update-discovery response for application-defined policy. */
public sealed class UpdateParameterValue {
    public data class StringValue(val value: String) : UpdateParameterValue()
    public data class LongValue(val value: Long) : UpdateParameterValue()
    public data class BooleanValue(val value: Boolean) : UpdateParameterValue()
}

/**
 * The normal update result together with application-defined discovery parameters.
 *
 * Parameters are transported by the discovery response and are not covered by the release
 * manifest signature. Applications decide whether and how to use them.
 */
public data class UpdateCheckWithParametersResult(
    val result: UpdateCheckResult,
    val parameters: Map<String, UpdateParameterValue>,
)
