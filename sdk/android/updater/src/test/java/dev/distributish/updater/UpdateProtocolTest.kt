package dev.distributish.updater

import com.sun.net.httpserver.HttpExchange
import com.sun.net.httpserver.HttpServer
import org.json.JSONObject
import org.junit.After
import org.junit.Assert.assertArrayEquals
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertNotNull
import org.junit.Assert.assertThrows
import org.junit.Assert.assertTrue
import org.junit.Before
import org.junit.Test
import java.net.InetSocketAddress
import java.nio.file.Files
import java.security.AlgorithmParameters
import java.security.KeyPair
import java.security.KeyPairGenerator
import java.security.MessageDigest
import java.security.Signature
import java.security.spec.ECGenParameterSpec
import java.security.spec.ECParameterSpec
import java.util.Base64
import java.util.concurrent.CountDownLatch
import java.util.concurrent.atomic.AtomicInteger
import kotlin.concurrent.thread

class UpdateProtocolTest {
    private lateinit var server: HttpServer
    private lateinit var keyPair: KeyPair
    private lateinit var baseUrl: String
    private val apk = ByteArray(180_000) { (it * 31).toByte() }

    @Before
    fun setUp() {
        keyPair = KeyPairGenerator.getInstance("EC").apply {
            initialize(ECGenParameterSpec("secp256r1"))
        }.generateKeyPair()
        server = HttpServer.create(InetSocketAddress("localhost", 0), 0)
        server.start()
        baseUrl = "http://localhost:${server.address.port}"
    }

    @After
    fun tearDown() {
        server.stop(0)
    }

    @Test
    fun checksSignatureAndDownloadsVerifiedApk() {
        installUpdateEndpoints()
        val protocol = UpdateProtocol(config())

        val offer = protocol.check(100)
        assertNotNull(offer)
        val directory = Files.createTempDirectory("distributish-test").toFile()
        val downloaded = protocol.download(offer!!, directory) { _, _ -> }

        assertEquals(101, offer.build)
        assertArrayEquals(apk, downloaded.readBytes())
    }

    @Test
    fun ownsGenuineOfferReturnedByProtocol() {
        installUpdateEndpoints()
        val protocol = UpdateProtocol(config())

        val offer = protocol.check(100)!!

        assertTrue(protocol.owns(offer))
    }

    @Test
    fun doesNotOwnFabricatedOffer() {
        val protocol = UpdateProtocol(config())
        val offer = UpdateOffer(101, "sample.apk", apk.size.toLong(), sha256(apk), "/download")

        assertFalse(protocol.owns(offer))
    }

    @Test
    fun copyingGenuineOfferDropsVerification() {
        installUpdateEndpoints()
        val protocol = UpdateProtocol(config())

        val copy = protocol.check(100)!!.copy()

        assertFalse(protocol.owns(copy))
    }

    @Test
    fun anotherProtocolDoesNotOwnGenuineOffer() {
        installUpdateEndpoints()
        val source = UpdateProtocol(config())
        val other = UpdateProtocol(config())

        val offer = source.check(100)!!

        assertFalse(other.owns(offer))
    }

    @Test
    fun rejectsManifestChangedAfterSigning() {
        val signed = manifest()
        val signature = sign(signed)
        val changed = String(signed).replace("\"build\":101", "\"build\":102").toByteArray()
        installUpdateEndpoints(changed, signature)

        val error = assertThrows(UpdateException::class.java) { UpdateProtocol(config()).check(100) }

        assertTrue(error.message!!.contains("signature"))
    }

    @Test
    fun rejectsManifestForAnotherTarget() {
        val manifest = JSONObject(String(manifest())).put("architecture", "arm64").toString().toByteArray()
        installUpdateEndpoints(manifest, sign(manifest))

        val error = assertThrows(UpdateException::class.java) { UpdateProtocol(config()).check(100) }

        assertTrue(error.message!!.contains("architecture"))
    }

    @Test
    fun returnsNoUpdateForRepositoryNoUpdateResponse() {
        var query: String? = null
        server.createContext("/api/v1/apps/sample-app/updates") { exchange ->
            query = exchange.requestURI.rawQuery
            exchange.respond(200, JSONObject().put("status", "no_update").toString().toByteArray())
        }

        val offer = UpdateProtocol(config()).check(100)

        assertEquals(null, offer)
        assertEquals("channel=stable&platform=android&architecture=universal&build=100", query)
    }

    @Test
    fun returnsTypedParametersWithAvailableUpdate() {
        val parameters = JSONObject()
            .put("show_update_banner", true)
            .put("min_app_build", Long.MAX_VALUE)
            .put("minimum_message", "build 101 is required")
        installUpdateEndpoints(parameters = parameters)

        val response = UpdateProtocol(config()).checkWithParameters(100)

        assertEquals(101L, response.offer?.build)
        assertEquals(UpdateParameterValue.BooleanValue(true), response.parameters["show_update_banner"])
        assertEquals(UpdateParameterValue.LongValue(Long.MAX_VALUE), response.parameters["min_app_build"])
        assertEquals(
            UpdateParameterValue.StringValue("build 101 is required"),
            response.parameters["minimum_message"],
        )
        assertThrows(UnsupportedOperationException::class.java) {
            @Suppress("UNCHECKED_CAST")
            (response.parameters as MutableMap<String, UpdateParameterValue>)["other"] =
                UpdateParameterValue.BooleanValue(true)
        }
        assertEquals(101L, UpdateProtocol(config()).check(100)?.build)
    }

    @Test
    fun returnsParametersWithNoUpdateAndTreatsMissingParametersAsEmpty() {
        var includeParameters = true
        server.createContext("/api/v1/apps/sample-app/updates") { exchange ->
            val response = JSONObject().put("status", "no_update")
            if (includeParameters) {
                response.put("parameters", JSONObject().put("min_resource_version", 4_294_967_296L))
            }
            exchange.respond(200, response.toString().toByteArray())
        }
        val protocol = UpdateProtocol(config())

        val withParameters = protocol.checkWithParameters(100)
        includeParameters = false
        val withoutParameters = protocol.checkWithParameters(100)

        assertEquals(null, withParameters.offer)
        assertEquals(
            UpdateParameterValue.LongValue(4_294_967_296L),
            withParameters.parameters["min_resource_version"],
        )
        assertTrue(withoutParameters.parameters.isEmpty())
    }

    @Test
    fun rejectsUnsupportedParameterShapesAndValues() {
        var parameters: Any = "not an object"
        server.createContext("/api/v1/apps/sample-app/updates") { exchange ->
            val response = JSONObject().put("status", "no_update").put("parameters", parameters)
            exchange.respond(200, response.toString().toByteArray())
        }
        val protocol = UpdateProtocol(config())

        assertThrows(UpdateException::class.java) { protocol.checkWithParameters(100) }
        parameters = JSONObject().put("fraction", 1.5)
        assertThrows(UpdateException::class.java) { protocol.checkWithParameters(100) }
        parameters = JSONObject().put("nested", JSONObject())
        assertThrows(UpdateException::class.java) { protocol.checkWithParameters(100) }
        parameters = JSONObject().put("empty", JSONObject.NULL)
        assertThrows(UpdateException::class.java) { protocol.checkWithParameters(100) }
    }

    @Test
    fun reportsRepositoryBadRequestAndNotFoundResponses() {
        var status = 400
        server.createContext("/api/v1/apps/sample-app/updates") { it.respondEmpty(status) }
        val protocol = UpdateProtocol(config())

        val badRequest = assertThrows(UpdateException::class.java) { protocol.check(100) }
        status = 404
        val notFound = assertThrows(UpdateException::class.java) { protocol.check(100) }

        assertTrue(badRequest.message!!.contains("400"))
        assertTrue(notFound.message!!.contains("404"))
    }

    @Test
    fun rejectsManifestSignedByAnotherKey() {
        val otherKeyPair = generateKeyPair()
        installUpdateEndpoints()
        val wrongKeyConfig = config().copy(publicKeyPem = publicKeyPem(otherKeyPair))

        val error = assertThrows(UpdateException::class.java) {
            UpdateProtocol(wrongKeyConfig).check(100)
        }

        assertTrue(error.message!!.contains("signature"))
    }

    @Test
    fun rejectsEqualAndLowerSignedBuilds() {
        var currentManifest = manifest(100)
        server.createContext("/api/v1/apps/sample-app/updates") { exchange ->
            val response = JSONObject()
                .put("status", "update")
                .put("manifest_url", "/manifest")
                .put("signature_url", "/signature")
                .toString().toByteArray()
            exchange.respond(200, response)
        }
        server.createContext("/manifest") { it.respond(200, currentManifest) }
        server.createContext("/signature") { it.respond(200, sign(currentManifest)) }
        val protocol = UpdateProtocol(config())

        val equal = assertThrows(UpdateException::class.java) { protocol.check(100) }
        currentManifest = manifest(99)
        val lower = assertThrows(UpdateException::class.java) { protocol.check(100) }

        assertTrue(equal.message!!.contains("newer"))
        assertTrue(lower.message!!.contains("newer"))
    }

    @Test
    fun rejectsRedirectsForManifestRequests() {
        var redirectedRequestCount = 0
        server.createContext("/api/v1/apps/sample-app/updates") { exchange ->
            val response = JSONObject()
                .put("status", "update")
                .put("manifest_url", "/manifest-redirect")
                .put("signature_url", "/signature")
                .toString().toByteArray()
            exchange.respond(200, response)
        }
        server.createContext("/manifest-redirect") { it.redirect(baseUrl + "/redirected-manifest") }
        server.createContext("/redirected-manifest") { exchange ->
            redirectedRequestCount++
            exchange.respond(200, manifest())
        }

        val error = assertThrows(UpdateException::class.java) { UpdateProtocol(config()).check(100) }

        assertTrue(error.message!!.contains("307"))
        assertEquals(0, redirectedRequestCount)
    }

    @Test
    fun offersResumeOnlyForNonemptyIncompleteDownloads() {
        val directory = Files.createTempDirectory("distributish-prompt").toFile()
        try {
            val protocol = UpdateProtocol(config())
            val offer = offer()
            val partial = partialFile(directory, offer)
            partial.createNewFile()
            assertEquals(DownloadAction.DOWNLOAD, protocol.downloadAction(offer, directory))

            partial.writeBytes(apk.copyOf(4_096))
            assertEquals(DownloadAction.RESUME, protocol.downloadAction(offer, directory))

            // A previous process may have exited immediately before renaming the verified file.
            partial.writeBytes(apk)
            assertEquals(DownloadAction.INSTALL, protocol.downloadAction(offer, directory))
            val completed = protocol.download(offer, directory) { _, _ -> }
            assertArrayEquals(apk, completed.readBytes())
            assertFalse(partial.exists())
        } finally {
            directory.deleteRecursively()
        }
    }

    @Test
    fun resumesPartialDownloadWithRange() {
        var observedRange: String? = null
        server.createContext("/api/v1/artifacts/file/download") { exchange ->
            observedRange = exchange.requestHeaders.getFirst("Range")
            val offset = observedRange!!.removePrefix("bytes=").removeSuffix("-").toInt()
            exchange.responseHeaders.add("Content-Range", "bytes $offset-${apk.lastIndex}/${apk.size}")
            exchange.respond(206, apk.copyOfRange(offset, apk.size))
        }
        val offer = UpdateOffer(101, "sample.apk", apk.size.toLong(), sha256(apk), "/api/v1/artifacts/file/download")
        val directory = Files.createTempDirectory("distributish-resume").toFile()
        val partial = partialFile(directory, offer)
        partial.writeBytes(apk.copyOfRange(0, 4_096))

        val result = UpdateProtocol(config()).download(offer, directory) { _, _ -> }

        assertEquals("bytes=4096-", observedRange)
        assertArrayEquals(apk, result.readBytes())
    }

    @Test
    fun replacesThePartialWhenTheServerIgnoresRange() {
        val directory = Files.createTempDirectory("distributish-range-fallback").toFile()
        try {
            var requested: String? = null
            server.createContext("/api/v1/artifacts/file/download") { exchange ->
                requested = exchange.requestHeaders.getFirst("Range")
                exchange.respond(200, apk)
            }
            val protocol = UpdateProtocol(config())
            val offer = offer()
            val partial = partialFile(directory, offer)
            partial.writeBytes(ByteArray(4_096))
            val progress = mutableListOf<Long>()

            val completed = protocol.download(offer, directory) { bytes, _ -> progress.add(bytes) }

            assertEquals("bytes=4096-", requested)
            assertEquals(0L, progress.first())
            assertArrayEquals(apk, completed.readBytes())
            assertFalse(partial.exists())
        } finally {
            directory.deleteRecursively()
        }
    }

    @Test
    fun retriesFromOriginalArtifactUrlAndUsesFreshDirectRedirect() {
        var originRequests = 0
        val originRanges = mutableListOf<String?>()
        val originQueries = mutableListOf<String?>()
        var redirectedRange: String? = null
        server.createContext("/api/v1/artifacts/file/download") { exchange ->
            originRequests++
            originRanges += exchange.requestHeaders.getFirst("Range")
            originQueries += exchange.requestURI.rawQuery
            exchange.redirect(baseUrl + "/fresh-$originRequests")
        }
        server.createContext("/fresh-1") { exchange ->
            exchange.sendResponseHeaders(200, 0)
            exchange.responseBody.use { it.write(apk, 0, 4_096) }
        }
        server.createContext("/fresh-2") { exchange ->
            val offset = 4_096
            redirectedRange = exchange.requestHeaders.getFirst("Range")
            exchange.responseHeaders.add("Content-Range", "bytes $offset-${apk.lastIndex}/${apk.size}")
            exchange.respond(206, apk.copyOfRange(offset, apk.size))
        }
        val offer = offer()
        val directory = Files.createTempDirectory("distributish-fresh-direct").toFile()
        val protocol = UpdateProtocol(config())

        assertThrows(UpdateException::class.java) { protocol.download(offer, directory) { _, _ -> } }
        val result = protocol.download(offer, directory) { _, _ -> }

        assertEquals(2, originRequests)
        assertEquals(listOf(null, "bytes=4096-"), originRanges)
        assertEquals(listOf("direct=1", "direct=1"), originQueries)
        assertEquals("bytes=4096-", redirectedRange)
        assertArrayEquals(apk, result.readBytes())
    }

    @Test
    fun rejectsASecondArtifactRedirectHop() {
        var secondHopRequests = 0
        server.createContext("/api/v1/artifacts/file/download") { it.redirect(baseUrl + "/first-hop") }
        server.createContext("/first-hop") { it.redirect(baseUrl + "/second-hop") }
        server.createContext("/second-hop") { exchange ->
            secondHopRequests++
            exchange.respond(200, apk)
        }
        val directory = Files.createTempDirectory("distributish-second-hop").toFile()

        val error = assertThrows(UpdateException::class.java) {
            UpdateProtocol(config()).download(offer(), directory) { _, _ -> }
        }

        assertTrue(error.message!!.contains("307"))
        assertEquals(0, secondHopRequests)
    }

    @Test
    fun removesCorruptCompletePartialBeforeRetrying() {
        var observedRange: String? = "unset"
        server.createContext("/api/v1/artifacts/file/download") { exchange ->
            observedRange = exchange.requestHeaders.getFirst("Range")
            exchange.respond(200, apk)
        }
        val offer = offer()
        val directory = Files.createTempDirectory("distributish-corrupt-full").toFile()
        partialFile(directory, offer).writeBytes(ByteArray(apk.size) { 7 })

        val result = UpdateProtocol(config()).download(offer, directory) { _, _ -> }

        assertEquals(null, observedRange)
        assertArrayEquals(apk, result.readBytes())
    }

    @Test
    fun deletesNewCompleteDownloadWhenDigestDoesNotMatch() {
        val corrupted = apk.copyOf().also { it[0] = (it[0] + 1).toByte() }
        server.createContext("/api/v1/artifacts/file/download") { it.respond(200, corrupted) }
        val offer = offer()
        val directory = Files.createTempDirectory("distributish-bad-download").toFile()
        val partial = partialFile(directory, offer)

        assertThrows(UpdateException::class.java) {
            UpdateProtocol(config()).download(offer, directory) { _, _ -> }
        }

        assertTrue(!partial.exists())
    }

    @Test
    fun rejectsWrongContentRangeWithoutChangingPartial() {
        server.createContext("/api/v1/artifacts/file/download") { exchange ->
            exchange.responseHeaders.add("Content-Range", "bytes 0-${apk.lastIndex}/${apk.size}")
            exchange.respond(206, apk)
        }
        val offer = offer()
        val directory = Files.createTempDirectory("distributish-wrong-range").toFile()
        val partial = partialFile(directory, offer)
        val original = apk.copyOfRange(0, 4_096)
        partial.writeBytes(original)

        val error = assertThrows(UpdateException::class.java) {
            UpdateProtocol(config()).download(offer, directory) { _, _ -> }
        }

        assertTrue(error.message!!.contains("range"))
        assertArrayEquals(original, partial.readBytes())
    }

    @Test
    fun rejectsContentLengthThatDoesNotCoverDeclaredRange() {
        server.createContext("/api/v1/artifacts/file/download") { exchange ->
            val offset = 4_096
            exchange.responseHeaders.add("Content-Range", "bytes $offset-${apk.lastIndex}/${apk.size}")
            exchange.respond(206, apk.copyOfRange(offset, offset + 1_024))
        }
        val offer = offer()
        val directory = Files.createTempDirectory("distributish-wrong-length").toFile()
        val partial = partialFile(directory, offer)
        partial.writeBytes(apk.copyOfRange(0, 4_096))

        val error = assertThrows(UpdateException::class.java) {
            UpdateProtocol(config()).download(offer, directory) { _, _ -> }
        }

        assertTrue(error.message!!.contains("length"))
        assertEquals(4_096, partial.length())
    }

    @Test
    fun retainsShortPartialResponseForAnotherResume() {
        server.createContext("/api/v1/artifacts/file/download") { exchange ->
            val offset = exchange.requestHeaders.getFirst("Range")
                .removePrefix("bytes=").removeSuffix("-").toInt()
            exchange.responseHeaders.add("Content-Range", "bytes $offset-${apk.lastIndex}/${apk.size}")
            exchange.sendResponseHeaders(206, 0)
            exchange.responseBody.use { it.write(apk, offset, 1_024) }
        }
        val offer = offer()
        val directory = Files.createTempDirectory("distributish-short-range").toFile()
        val partial = partialFile(directory, offer)
        partial.writeBytes(apk.copyOfRange(0, 4_096))

        assertThrows(UpdateException::class.java) {
            UpdateProtocol(config()).download(offer, directory) { _, _ -> }
        }

        assertEquals(5_120, partial.length())
        assertArrayEquals(apk.copyOfRange(0, 5_120), partial.readBytes())
    }

    @Test
    fun discardsCorruptCacheAtThePromptAndRechecksBeforeInstallation() {
        val directory = Files.createTempDirectory("distributish-corrupt-cache").toFile()
        try {
            installUpdateEndpoints()
            val protocol = UpdateProtocol(config())
            val offer = protocol.check(100)!!
            val completed = cachedFile(directory, offer)
            val corrupted = apk.copyOf().apply { this[0]++ }
            completed.writeBytes(corrupted)
            assertEquals(DownloadAction.DOWNLOAD, protocol.downloadAction(offer, directory))
            assertFalse(completed.exists())

            protocol.download(offer, directory) { _, _ -> }
            assertEquals(DownloadAction.INSTALL, protocol.downloadAction(offer, directory))
            completed.writeBytes(corrupted)
            val retried = protocol.download(offer, directory) { _, _ -> }
            assertArrayEquals(apk, retried.readBytes())
        } finally {
            directory.deleteRecursively()
        }
    }

    @Test
    fun isolatesCachedFilesForDifferentSignedArtifacts() {
        val otherApk = apk.copyOf().also { it[0] = (it[0] + 1).toByte() }
        server.createContext("/first") { it.respond(200, apk) }
        server.createContext("/second") { it.respond(200, otherApk) }
        val first = offer(path = "/first")
        val second = offer(bytes = otherApk, path = "/second")
        val directory = Files.createTempDirectory("distributish-isolated-cache").toFile()
        val protocol = UpdateProtocol(config())

        val firstFile = protocol.download(first, directory) { _, _ -> }
        val secondFile = protocol.download(second, directory) { _, _ -> }

        assertTrue(firstFile != secondFile)
        assertArrayEquals(apk, firstFile.readBytes())
        assertArrayEquals(otherApk, secondFile.readBytes())
    }

    @Test
    fun prunesOnlyStaleUpdaterDownloads() {
        val directory = Files.createTempDirectory("distributish-prune-cache").toFile()
        val active = offer()
        val activeApk = cachedFile(directory, active)
        val activePartial = partialFile(directory, active)
        val pending = directory.resolve("102-${"A".repeat(64).lowercase()}.apk")
        val staleApk = directory.resolve("99-${"B".repeat(64).lowercase()}.apk")
        val stalePartial = directory.resolve(staleApk.name + ".part")
        val unrelated = directory.resolve("host-owned.apk")
        val malformed = directory.resolve("099-${"C".repeat(64).lowercase()}.apk")
        val updaterNamedDirectory = directory.resolve("103-${"D".repeat(64).lowercase()}.apk")
        listOf(activeApk, activePartial, pending, staleApk, stalePartial, unrelated, malformed)
            .forEach { it.writeBytes(byteArrayOf(1)) }
        updaterNamedDirectory.mkdir()

        UpdateProtocol(config()).pruneDownloads(
            directory,
            setOf(activeApk, activePartial, pending),
        )

        assertTrue(activeApk.exists())
        assertTrue(activePartial.exists())
        assertTrue(pending.exists())
        assertTrue(!staleApk.exists())
        assertTrue(!stalePartial.exists())
        assertTrue(unrelated.exists())
        assertTrue(malformed.exists())
        assertTrue(updaterNamedDirectory.exists())
    }

    @Test
    fun prunesInstalledBuildsWithoutDiscardingANewerResumableDownload() {
        val directory = Files.createTempDirectory("distributish-installed-cache").toFile()
        try {
            val installed = offer()
            cachedFile(directory, installed).createNewFile()
            partialFile(directory, installed).createNewFile()
            val resumable = partialFile(directory, installed.copy(build = installed.build + 1)).apply { createNewFile() }
            UpdateProtocol(config()).pruneDownloads(directory, emptyList(), throughBuild = installed.build)
            assertEquals(setOf(resumable), directory.listFiles()!!.toSet())
        } finally {
            directory.deleteRecursively()
        }
    }

    @Test
    fun prunesSupersededAndWithdrawnDownloadsWhilePreservingSelectedFiles() {
        val directory = Files.createTempDirectory("distributish-discovery-cache").toFile()
        try {
            val current = offer()
            val currentApk = cachedFile(directory, current).apply { createNewFile() }
            val currentPartial = partialFile(directory, current).apply { createNewFile() }
            val active = partialFile(directory, current.copy(build = 102)).apply { createNewFile() }
            val pending = cachedFile(directory, current.copy(build = 103)).apply { createNewFile() }
            val superseded = cachedFile(directory, current.copy(sha256 = "B".repeat(64))).apply { createNewFile() }
            val withdrawn = partialFile(directory, current.copy(build = 999)).apply { createNewFile() }

            UpdateProtocol(config()).pruneDownloads(
                directory,
                listOf(currentApk, currentPartial, active, pending),
            )

            assertEquals(
                setOf(currentApk, currentPartial, active, pending),
                directory.listFiles()!!.toSet(),
            )
            assertFalse(superseded.exists())
            assertFalse(withdrawn.exists())
        } finally {
            directory.deleteRecursively()
        }
    }

    @Test
    fun serializesConcurrentDownloadsOfTheSameArtifact() {
        val requests = AtomicInteger()
        server.createContext("/api/v1/artifacts/file/download") { exchange ->
            requests.incrementAndGet()
            exchange.respond(200, apk)
        }
        val offer = offer()
        val directory = Files.createTempDirectory("distributish-concurrent").toFile()
        val start = CountDownLatch(1)
        val results = arrayOfNulls<ByteArray>(2)
        val errors = arrayOfNulls<Throwable>(2)
        val workers = (0..1).map { index ->
            thread {
                start.await()
                try {
                    results[index] = UpdateProtocol(config()).download(offer, directory) { _, _ -> }.readBytes()
                } catch (error: Throwable) {
                    errors[index] = error
                }
            }
        }

        start.countDown()
        workers.forEach { it.join() }

        assertEquals(listOf(null, null), errors.toList())
        assertArrayEquals(apk, results[0])
        assertArrayEquals(apk, results[1])
        assertEquals(1, requests.get())
    }

    @Test
    fun rejectsFractionalJsonNumbersEvenWhenNumericallyIntegral() {
        val manifest = String(manifest()).replace("\"build\":101", "\"build\":101.0").toByteArray()
        installUpdateEndpoints(manifest, sign(manifest))

        val error = assertThrows(UpdateException::class.java) { UpdateProtocol(config()).check(100) }

        assertTrue(error.message!!.contains("integer"))
    }

    @Test
    fun identifiesP256ByAllCurveParameters() {
        val parameters = AlgorithmParameters.getInstance("EC").apply {
            init(ECGenParameterSpec("secp256r1"))
        }.getParameterSpec(ECParameterSpec::class.java)
        val different = ECParameterSpec(
            parameters.curve,
            parameters.generator,
            parameters.order,
            parameters.cofactor + 1,
        )

        assertTrue(matchesP256(parameters, parameters))
        assertTrue(!matchesP256(different, parameters))
    }

    @Test
    fun rejectsEmulatorGatewayAsAnInsecureBaseUrl() {
        val unsafe = config().copy(baseUrl = "http://10.0.2.2:${server.address.port}")

        assertThrows(IllegalArgumentException::class.java) { UpdateProtocol(unsafe) }
    }

    private fun installUpdateEndpoints(
        manifest: ByteArray = manifest(),
        signature: ByteArray = sign(manifest),
        parameters: JSONObject? = null,
    ) {
        server.createContext("/api/v1/apps/sample-app/updates") { exchange ->
            val response = JSONObject()
                .put("status", "update")
                .put("manifest_url", "/api/v1/releases/release/manifest.json")
                .put("signature_url", "/api/v1/releases/release/manifest.sig")
            if (parameters != null) response.put("parameters", parameters)
            val bytes = response
                .toString().toByteArray()
            exchange.respond(200, bytes)
        }
        server.createContext("/api/v1/releases/release/manifest.json") { it.respond(200, manifest) }
        server.createContext("/api/v1/releases/release/manifest.sig") { it.respond(200, signature) }
        server.createContext("/api/v1/artifacts/file/download") { it.respond(200, apk) }
    }

    private fun manifest(build: Long = 101): ByteArray = JSONObject()
        .put("schema_version", 1)
        .put("release_id", "release")
        .put("kind", "installer")
        .put("app_id", "sample-app")
        .put("channel", "stable")
        .put("platform", "android")
        .put("architecture", "universal")
        .put("build", build)
        .put("full", JSONObject()
            .put("id", "file")
            .put("url", "/api/v1/artifacts/file/download")
            .put("file_name", "sample.apk")
            .put("length", apk.size)
            .put("sha256", sha256(apk)))
        .toString().toByteArray()

    private fun offer(
        bytes: ByteArray = apk,
        path: String = "/api/v1/artifacts/file/download",
    ) = UpdateOffer(101, "sample.apk", bytes.size.toLong(), sha256(bytes), path)

    private fun partialFile(directory: java.io.File, offer: UpdateOffer) = directory.resolve(
        "${offer.build}-${offer.sha256.lowercase()}.apk.part",
    )

    private fun cachedFile(directory: java.io.File, offer: UpdateOffer) = directory.resolve(
        "${offer.build}-${offer.sha256.lowercase()}.apk",
    )

    private fun config() = UpdateConfig(
        baseUrl = baseUrl,
        appId = "sample-app",
        publicKeyPem = publicKeyPem(),
    )

    private fun publicKeyPem(pair: KeyPair = keyPair): String {
        val body = Base64.getMimeEncoder(64, "\n".toByteArray()).encodeToString(pair.public.encoded)
        return "-----BEGIN PUBLIC KEY-----\n$body\n-----END PUBLIC KEY-----"
    }

    private fun generateKeyPair(): KeyPair = KeyPairGenerator.getInstance("EC").apply {
        initialize(ECGenParameterSpec("secp256r1"))
    }.generateKeyPair()

    private fun sign(bytes: ByteArray): ByteArray {
        val der = Signature.getInstance("SHA256withECDSA").run {
            initSign(keyPair.private)
            update(bytes)
            sign()
        }
        return derToP1363(der)
    }

    private fun derToP1363(der: ByteArray): ByteArray {
        var offset = 2
        check(der[0] == 0x30.toByte())
        check(der[offset++] == 0x02.toByte())
        val rLength = der[offset++].toInt()
        val r = der.copyOfRange(offset, offset + rLength)
        offset += rLength
        check(der[offset++] == 0x02.toByte())
        val sLength = der[offset++].toInt()
        val s = der.copyOfRange(offset, offset + sLength)
        return normalizeInteger(r) + normalizeInteger(s)
    }

    private fun normalizeInteger(value: ByteArray): ByteArray {
        val unsigned = value.dropWhile { it == 0.toByte() }.toByteArray()
        check(unsigned.size <= 32)
        return ByteArray(32 - unsigned.size) + unsigned
    }

    private fun sha256(bytes: ByteArray): String =
        MessageDigest.getInstance("SHA-256").digest(bytes).joinToString("") { "%02X".format(it) }

    private fun HttpExchange.respond(status: Int, content: ByteArray) {
        sendResponseHeaders(status, content.size.toLong())
        responseBody.use { it.write(content) }
    }

    private fun HttpExchange.respondEmpty(status: Int) {
        sendResponseHeaders(status, -1)
        close()
    }

    private fun HttpExchange.redirect(location: String) {
        responseHeaders.add("Location", location)
        respondEmpty(307)
    }
}
