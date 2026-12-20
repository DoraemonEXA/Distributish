package dev.distributish.updater

import org.json.JSONObject
import java.io.ByteArrayOutputStream
import java.io.File
import java.io.FileInputStream
import java.io.FileOutputStream
import java.io.IOException
import java.net.HttpURLConnection
import java.net.URI
import java.net.URL
import java.net.URLEncoder
import java.math.BigInteger
import java.nio.charset.StandardCharsets
import java.security.AlgorithmParameters
import java.security.KeyFactory
import java.security.MessageDigest
import java.security.Signature
import java.security.interfaces.ECPublicKey
import java.security.spec.ECGenParameterSpec
import java.security.spec.ECParameterSpec
import java.security.spec.X509EncodedKeySpec
import java.util.Collections
import java.util.Locale
import java.util.concurrent.ConcurrentHashMap

/** A signed and verified installer update returned by Distributish. */
public data class UpdateOffer(
    val build: Long,
    val fileName: String,
    val length: Long,
    val sha256: String,
    internal val artifactPath: String,
) {
    internal var verificationOwner: Any? = null
        private set

    internal fun markVerified(owner: Any) {
        verificationOwner = owner
    }
}

/** A network, protocol, signature, or artifact-integrity failure. */
public class UpdateException private constructor(
    message: String,
    cause: Throwable?,
    internal val messageResource: Int?,
    internal val httpStatus: Int?,
) : IOException(message, cause) {
    public constructor(message: String, cause: Throwable? = null) : this(message, cause, null, null)

    internal constructor(message: String, messageResource: Int, httpStatus: Int? = null)
        : this(message, null, messageResource, httpStatus)
}

internal enum class DownloadAction { DOWNLOAD, RESUME, INSTALL }

/** Blocking signed-protocol client. The SDK invokes it on its worker executor. */
internal class UpdateProtocol(private val config: UpdateConfig) {
    private val baseUri = URI(config.baseUrl.trimEnd('/') + "/").also(::validateBaseUri)
    private val manifestPublicKey = parsePublicKey(config.publicKeyPem)
    private val verificationOwner = Any()

    fun owns(offer: UpdateOffer): Boolean = offer.verificationOwner === verificationOwner

    fun check(installedBuild: Long): UpdateOffer? = checkWithParameters(installedBuild).offer

    fun checkWithParameters(installedBuild: Long): ProtocolCheckResult = translateFailures("无法完成更新检查，请检查网络连接后重试。") {
        require(installedBuild >= 0) { "Installed build must not be negative" }
        val query = listOf(
            "channel" to config.channel,
            "platform" to PLATFORM,
            "architecture" to ARCHITECTURE,
            "build" to installedBuild.toString(),
        ).joinToString("&") { (name, value) -> "$name=${encode(value)}" }
        val path = "/api/v1/apps/${encode(config.appId)}/updates?$query"
        val discovery = JSONObject(String(readSameSite(path, DISCOVERY_LIMIT, discovery = true), StandardCharsets.UTF_8))
        val parameters = discovery.readParameters()
        when (discovery.requireString("status")) {
            "no_update" -> ProtocolCheckResult(null, parameters)
            "update" -> {
                val manifest = readSameSite(discovery.requireString("manifest_url"), MANIFEST_LIMIT)
                val signature = readSameSite(discovery.requireString("signature_url"), SIGNATURE_LIMIT)
                verifySignature(manifest, signature)
                ProtocolCheckResult(
                    parseOffer(JSONObject(String(manifest, StandardCharsets.UTF_8)), installedBuild),
                    parameters,
                )
            }
            else -> throw UpdateException("Unknown discovery status")
        }
    }

    /** A hint for the prompt only. Recheck the bytes when the user accepts the offer. */
    fun downloadAction(offer: UpdateOffer, directory: File): DownloadAction {
        val (completed, partial) = downloadFiles(offer, directory)
        if (!completed.isFile && !partial.isFile) return DownloadAction.DOWNLOAD
        return try {
            synchronized(downloadLock(completed)) { inspectDownload(offer, completed, partial) }
        } catch (_: IOException) {
            // A cache read failure should not suppress the offer. Retry on explicit acceptance.
            DownloadAction.DOWNLOAD
        }
    }

    private fun downloadLock(completed: File) = DOWNLOAD_LOCKS.computeIfAbsent(completed.canonicalPath) { Any() }

    private fun inspectDownload(offer: UpdateOffer, completed: File, partial: File): DownloadAction {
        if (completed.matches(offer)) {
            if (partial.isFile) partial.delete()
            return DownloadAction.INSTALL
        }
        if (completed.isFile && !completed.delete()) throw UpdateException("Invalid cached APK could not be removed")
        if (!partial.isFile || partial.length() == 0L) return DownloadAction.DOWNLOAD
        if (partial.length() < offer.length) return DownloadAction.RESUME
        if (partial.matches(offer)) {
            if (!partial.renameTo(completed)) throw UpdateException("Could not finish the APK download")
            return DownloadAction.INSTALL
        }
        if (!partial.delete()) throw UpdateException("Invalid partial APK could not be removed")
        return DownloadAction.DOWNLOAD
    }

    fun download(
        offer: UpdateOffer,
        directory: File,
        progress: (downloaded: Long, total: Long) -> Unit,
    ): File = translateFailures("下载中断，请检查网络连接和可用空间后重试。") {
        if (!directory.exists() && !directory.mkdirs()) throw UpdateException("Could not create the update directory")
        if (!directory.isDirectory) throw UpdateException("Update path is not a directory")
        validateFileName(offer.fileName)
        if (offer.build < 0 || offer.length <= 0 || !SHA256_PATTERN.matches(offer.sha256)) {
            throw UpdateException("Update offer is invalid")
        }
        val (completed, partial) = downloadFiles(offer, directory)
        synchronized(downloadLock(completed)) {
            if (inspectDownload(offer, completed, partial) == DownloadAction.INSTALL) {
                progress(offer.length, offer.length)
                return@synchronized completed
            }

            downloadArtifact(offer, partial, progress)
            if (!partial.matches(offer)) {
                if (partial.length() >= offer.length && !partial.delete()) {
                    throw UpdateException("Invalid downloaded APK could not be removed")
                }
                throw UpdateException("Downloaded APK failed integrity verification", R.string.distributish_update_integrity)
            }
            if (!partial.renameTo(completed)) throw UpdateException("Could not finish the APK download")
            completed
        }
    }

    fun downloadFiles(offer: UpdateOffer, directory: File): List<File> {
        val completed = File(directory, "${offer.build}-${offer.sha256.lowercase(Locale.ROOT)}.apk")
        return listOf(completed, File(directory, completed.name + ".part"))
    }

    fun pruneDownloads(directory: File, preserveFiles: Collection<File>, throughBuild: Long = Long.MAX_VALUE) {
        val preservedPaths = preserveFiles.mapTo(HashSet()) { it.toPath().toAbsolutePath().normalize() }
        directory.listFiles()?.forEach { candidate ->
            val match = UPDATER_DOWNLOAD_PATTERN.matchEntire(candidate.name) ?: return@forEach
            val build = match.groupValues[1].toLongOrNull() ?: return@forEach
            if (build <= throughBuild && candidate.isFile &&
                candidate.toPath().toAbsolutePath().normalize() !in preservedPaths
            ) {
                candidate.delete()
            }
        }
    }

    private fun parseOffer(manifest: JSONObject, installedBuild: Long): UpdateOffer {
        if (manifest.requireLong("schema_version") != 1L || manifest.requireString("kind") != "installer") {
            throw UpdateException("Unsupported update manifest")
        }
        expect(manifest, "app_id", config.appId)
        expect(manifest, "channel", config.channel)
        expect(manifest, "platform", PLATFORM)
        expect(manifest, "architecture", ARCHITECTURE)
        val build = manifest.requireLong("build")
        if (build <= installedBuild) throw UpdateException("Manifest build is not newer than the installed app")
        val full = manifest.optJSONObject("full") ?: throw UpdateException("Manifest has no APK")
        val fileName = full.requireString("file_name")
        validateFileName(fileName)
        val length = full.requireLong("length")
        if (length <= 0) throw UpdateException("Manifest APK length is invalid")
        val sha256 = full.requireString("sha256").uppercase(Locale.ROOT)
        if (!SHA256_PATTERN.matches(sha256)) throw UpdateException("Manifest APK digest is invalid")
        val artifactPath = full.requireString("url")
        sameSiteUrl(artifactPath)
        return UpdateOffer(build, fileName, length, sha256, artifactPath).also {
            it.markVerified(verificationOwner)
        }
    }

    private fun downloadArtifact(offer: UpdateOffer, partial: File, progress: (Long, Long) -> Unit) {
        var existing = partial.length()
        val suffix = if (offer.artifactPath.contains('?')) "&direct=1" else "?direct=1"
        var connection = open(sameSiteUrl(offer.artifactPath + suffix), existing)
        try {
            if (connection.responseCode == HTTP_TEMPORARY_REDIRECT) {
                val location = connection.getHeaderField("Location")
                    ?: throw UpdateException("Download redirect has no location")
                connection.disconnect()
                connection = open(validateDownloadRedirect(location), existing)
            }
        } catch (error: Throwable) {
            connection.disconnect()
            throw error
        }

        try {
            val status = connection.responseCode
            val append = status == HttpURLConnection.HTTP_PARTIAL && existing > 0
            val expectedResponseLength = when {
                status == HttpURLConnection.HTTP_OK -> {
                    existing = 0
                    offer.length
                }
                append -> validateContentRange(connection, existing, offer.length)
                else -> throw httpFailure(connection)
            }
            val declaredLength = connection.contentLengthLong
            if (declaredLength >= 0 && declaredLength != expectedResponseLength) {
                throw UpdateException("Download response length does not match its range")
            }
            progress(existing, offer.length)
            connection.inputStream.use { input ->
                FileOutputStream(partial, append).buffered().use { output ->
                    val buffer = ByteArray(BUFFER_SIZE)
                    var downloaded = existing
                    while (true) {
                        val count = input.read(buffer)
                        if (count < 0) break
                        downloaded += count
                        if (downloaded > offer.length) throw UpdateException("Downloaded APK is longer than the manifest")
                        output.write(buffer, 0, count)
                        progress(downloaded, offer.length)
                    }
                    if (downloaded - existing != expectedResponseLength) {
                        throw UpdateException("Download response ended before its declared range")
                    }
                }
            }
        } finally {
            connection.disconnect()
        }
    }

    private fun validateContentRange(connection: HttpURLConnection, existing: Long, total: Long): Long {
        val value = connection.getHeaderField("Content-Range")
            ?: throw UpdateException("Partial download response has no Content-Range")
        val match = CONTENT_RANGE_PATTERN.matchEntire(value)
            ?: throw UpdateException("Partial download response has an invalid Content-Range")
        val start = match.groupValues[1].toLongOrNull()
        val end = match.groupValues[2].toLongOrNull()
        val responseTotal = match.groupValues[3].toLongOrNull()
        if (start != existing || end == null || responseTotal != total || end != total - 1 || end < existing) {
            throw UpdateException("Partial download response does not match the requested range")
        }
        return end - existing + 1
    }

    private fun readSameSite(path: String, limit: Int, discovery: Boolean = false): ByteArray {
        val connection = open(sameSiteUrl(path), 0)
        try {
            if (connection.responseCode != HttpURLConnection.HTTP_OK) throw httpFailure(connection, discovery)
            connection.inputStream.use { input ->
                val output = ByteArrayOutputStream()
                val buffer = ByteArray(8 * 1024)
                while (true) {
                    val count = input.read(buffer)
                    if (count < 0) return output.toByteArray()
                    if (output.size() + count > limit) throw UpdateException("Server response is too large")
                    output.write(buffer, 0, count)
                }
            }
        } finally {
            connection.disconnect()
        }
    }

    private fun open(url: URL, offset: Long): HttpURLConnection =
        (url.openConnection() as HttpURLConnection).apply {
            instanceFollowRedirects = false
            connectTimeout = CONNECT_TIMEOUT_MILLIS
            readTimeout = READ_TIMEOUT_MILLIS
            requestMethod = "GET"
            setRequestProperty("Accept-Encoding", "identity")
            if (offset > 0) setRequestProperty("Range", "bytes=$offset-")
        }

    private fun verifySignature(manifest: ByteArray, signature: ByteArray) {
        if (signature.size != 64) throw UpdateException("Manifest signature must contain 64 bytes", R.string.distributish_update_manifest_signature)
        val verifier = Signature.getInstance("SHA256withECDSA")
        verifier.initVerify(manifestPublicKey)
        verifier.update(manifest)
        if (!verifier.verify(p1363ToDer(signature))) throw UpdateException("Manifest signature is invalid", R.string.distributish_update_manifest_signature)
    }

    private fun sameSiteUrl(path: String): URL {
        if (!path.startsWith('/') || path.startsWith("//") || '\\' in path) {
            throw UpdateException("Expected a same-site root-relative URL")
        }
        val value = URI(path)
        if (value.isAbsolute || value.rawAuthority != null || value.rawFragment != null) {
            throw UpdateException("Expected a same-site root-relative URL")
        }
        return baseUri.resolve(value).toURL()
    }

    private fun validateDownloadRedirect(location: String): URL {
        val uri = URI(location)
        if (!uri.isAbsolute || uri.host.isNullOrBlank() || uri.userInfo != null || uri.fragment != null) {
            throw UpdateException("Invalid download redirect")
        }
        val localDevelopment = baseUri.host in LOCAL_HOSTS && uri.host in LOCAL_HOSTS && uri.scheme == "http"
        if (uri.scheme != "https" && !localDevelopment) throw UpdateException("Download redirect must use HTTPS")
        return uri.toURL()
    }

    private fun httpFailure(connection: HttpURLConnection, discovery: Boolean = false): UpdateException {
        val status = connection.responseCode
        val messageResource = when (status) {
            400 -> R.string.distributish_update_invalid_request
            404 -> if (discovery) R.string.distributish_update_unpublished else R.string.distributish_update_withdrawn
            503 -> R.string.distributish_update_service_unavailable
            else -> R.string.distributish_update_http_error
        }
        return UpdateException("Update service returned HTTP $status", messageResource, status)
    }

    private fun File.matches(offer: UpdateOffer): Boolean {
        if (!isFile || length() != offer.length) return false
        val digest = MessageDigest.getInstance("SHA-256")
        FileInputStream(this).buffered().use { input ->
            val buffer = ByteArray(BUFFER_SIZE)
            while (true) {
                val count = input.read(buffer)
                if (count < 0) break
                digest.update(buffer, 0, count)
            }
        }
        return digest.digest().toHex() == offer.sha256
    }

    private companion object {
        const val PLATFORM = "android"
        const val ARCHITECTURE = "universal"
        const val BUFFER_SIZE = 64 * 1024
        const val DISCOVERY_LIMIT = 64 * 1024
        const val MANIFEST_LIMIT = 1024 * 1024
        const val SIGNATURE_LIMIT = 65
        const val CONNECT_TIMEOUT_MILLIS = 15_000
        const val READ_TIMEOUT_MILLIS = 60_000
        const val HTTP_TEMPORARY_REDIRECT = 307
        val SHA256_PATTERN = Regex("^[0-9A-F]{64}$")
        val LOCAL_HOSTS = setOf("localhost", "127.0.0.1", "::1")
        val CONTENT_RANGE_PATTERN = Regex("bytes ([0-9]+)-([0-9]+)/([0-9]+)")
        val UPDATER_DOWNLOAD_PATTERN = Regex("^(0|[1-9][0-9]*)-[0-9a-f]{64}\\.apk(?:\\.part)?$")
        val DOWNLOAD_LOCKS = ConcurrentHashMap<String, Any>()
        val P256_PARAMETERS: ECParameterSpec by lazy {
            AlgorithmParameters.getInstance("EC").apply {
                init(ECGenParameterSpec("secp256r1"))
            }.getParameterSpec(ECParameterSpec::class.java)
        }

        fun parsePublicKey(pem: String): ECPublicKey {
            val body = pem.lineSequence().filterNot { it.startsWith("-----") }.joinToString("")
            val encoded = try { java.util.Base64.getMimeDecoder().decode(body) }
            catch (error: IllegalArgumentException) { throw IllegalArgumentException("Manifest public key is not valid PEM", error) }
            val key = KeyFactory.getInstance("EC").generatePublic(X509EncodedKeySpec(encoded)) as? ECPublicKey
                ?: throw IllegalArgumentException("Manifest public key must be an EC public key")
            require(matchesP256(key.params, P256_PARAMETERS)) { "Manifest public key must use P-256" }
            return key
        }

        fun validateBaseUri(uri: URI) {
            require(uri.isAbsolute && uri.host != null && uri.userInfo == null && uri.query == null && uri.fragment == null) {
                "Base URL must be absolute and have no credentials, query, or fragment"
            }
            require(uri.scheme == "https" || uri.scheme == "http" && uri.host in LOCAL_HOSTS) {
                "Base URL must use HTTPS; loopback development may use HTTP"
            }
        }

        fun p1363ToDer(raw: ByteArray): ByteArray {
            fun integer(bytes: ByteArray): ByteArray {
                val stripped = bytes.dropWhile { it == 0.toByte() }.toByteArray()
                val unsigned = if (stripped.isEmpty()) byteArrayOf(0) else stripped
                return if (unsigned[0].toInt() and 0x80 != 0) byteArrayOf(0) + unsigned else unsigned
            }
            val r = integer(raw.copyOfRange(0, 32))
            val s = integer(raw.copyOfRange(32, 64))
            val length = 2 + r.size + 2 + s.size
            return byteArrayOf(0x30, length.toByte(), 0x02, r.size.toByte()) + r +
                byteArrayOf(0x02, s.size.toByte()) + s
        }

        fun validateFileName(value: String) {
            if (value.isBlank() || value.length > 255 || value == "." || value == ".." ||
                '/' in value || '\\' in value || value.any { it.code < 32 }
            ) throw UpdateException("Manifest APK file name is invalid")
        }

        fun encode(value: String): String = URLEncoder.encode(value, "UTF-8").replace("+", "%20")
    }
}

internal data class ProtocolCheckResult(
    val offer: UpdateOffer?,
    val parameters: Map<String, UpdateParameterValue>,
)

private fun JSONObject.requireString(name: String): String =
    if (has(name) && !isNull(name) && get(name) is String && getString(name).isNotBlank()) getString(name)
    else throw UpdateException("Missing or invalid manifest field: $name")

private fun JSONObject.requireLong(name: String): Long = try {
    if (!has(name) || isNull(name)) throw UpdateException("Missing or invalid manifest field: $name")
    when (val value = get(name)) {
        is Byte -> value.toLong()
        is Short -> value.toLong()
        is Int -> value.toLong()
        is Long -> value
        is BigInteger -> value.toString().toLongOrNull()
            ?: throw UpdateException("Manifest integer exceeds the supported range: $name")
        else -> throw UpdateException("Manifest field must be an integer: $name")
    }
} catch (error: UpdateException) {
    throw error
} catch (error: Exception) {
    throw UpdateException("Missing or invalid manifest field: $name", error)
}

private fun JSONObject.readParameters(): Map<String, UpdateParameterValue> {
    if (!has("parameters")) return emptyMap()
    val source = optJSONObject("parameters")
        ?: throw UpdateException("Discovery parameters must be an object")
    val result = linkedMapOf<String, UpdateParameterValue>()
    source.keys().forEach { name ->
        val value = when (val raw = source.get(name)) {
            is String -> UpdateParameterValue.StringValue(raw)
            is Boolean -> UpdateParameterValue.BooleanValue(raw)
            is Byte -> UpdateParameterValue.LongValue(raw.toLong())
            is Short -> UpdateParameterValue.LongValue(raw.toLong())
            is Int -> UpdateParameterValue.LongValue(raw.toLong())
            is Long -> UpdateParameterValue.LongValue(raw)
            is BigInteger -> UpdateParameterValue.LongValue(
                raw.toString().toLongOrNull()
                    ?: throw UpdateException("Discovery parameter integer exceeds the supported range: $name"),
            )
            else -> throw UpdateException("Discovery parameter must be a string, integer, or boolean: $name")
        }
        result[name] = value
    }
    return Collections.unmodifiableMap(result)
}

private fun expect(json: JSONObject, name: String, expected: String) {
    if (json.requireString(name) != expected) throw UpdateException("Manifest does not match the configured $name")
}

internal fun matchesP256(parameters: ECParameterSpec, expected: ECParameterSpec): Boolean =
    parameters.curve == expected.curve && parameters.generator == expected.generator &&
        parameters.order == expected.order && parameters.cofactor == expected.cofactor

private fun ByteArray.toHex(): String = joinToString("") { "%02X".format(it) }

private inline fun <T> translateFailures(message: String, action: () -> T): T = try {
    action()
} catch (error: UpdateException) {
    throw error
} catch (error: IllegalArgumentException) {
    throw error
} catch (error: Exception) {
    throw UpdateException(message, error)
}
