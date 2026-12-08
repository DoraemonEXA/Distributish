package dev.distributish.updater

import android.content.Context
import android.content.pm.PackageInfo
import android.content.pm.PackageManager
import android.os.Build
import java.io.File
import java.security.MessageDigest

internal object ApkIdentity {
    fun installedBuild(context: Context): Long = buildOf(packageInfo(context, context.packageName))

    fun verifyCandidate(context: Context, apk: File, expectedBuild: Long) {
        val manager = context.packageManager
        val candidate = archiveInfo(manager, apk)
            ?: throw UpdateException("下载的文件不是可安装的 APK。")
        if (candidate.packageName != context.packageName) {
            throw UpdateException("APK 包名与当前应用不匹配。")
        }
        val installed = packageInfo(context, context.packageName)
        val candidateBuild = buildOf(candidate)
        if (candidateBuild != expectedBuild || candidateBuild <= buildOf(installed)) {
            throw UpdateException("APK 的 versionCode 必须等于清单中的 build，并高于已安装版本。")
        }
        if (candidate.applicationInfo?.minSdkVersion?.let { it > Build.VERSION.SDK_INT } == true) {
            throw UpdateException("此 APK 需要更高版本的 Android。")
        }

        if (!hasCompatibleSigningIdentity(installed, candidate)) {
            throw UpdateException("APK 签名证书与当前应用不兼容。")
        }
    }

    @Suppress("DEPRECATION")
    private fun packageInfo(context: Context, packageName: String): PackageInfo {
        return if (Build.VERSION.SDK_INT >= 33) {
            context.packageManager.getPackageInfo(
                packageName,
                PackageManager.PackageInfoFlags.of(PackageManager.GET_SIGNING_CERTIFICATES.toLong()),
            )
        } else if (Build.VERSION.SDK_INT >= 28) {
            context.packageManager.getPackageInfo(packageName, PackageManager.GET_SIGNING_CERTIFICATES)
        } else {
            context.packageManager.getPackageInfo(packageName, PackageManager.GET_SIGNATURES)
        }
    }

    @Suppress("DEPRECATION")
    private fun archiveInfo(manager: PackageManager, apk: File): PackageInfo? {
        return if (Build.VERSION.SDK_INT >= 33) {
            manager.getPackageArchiveInfo(
                apk.absolutePath,
                PackageManager.PackageInfoFlags.of(PackageManager.GET_SIGNING_CERTIFICATES.toLong()),
            )
        } else if (Build.VERSION.SDK_INT >= 28) {
            manager.getPackageArchiveInfo(apk.absolutePath, PackageManager.GET_SIGNING_CERTIFICATES)
        } else {
            manager.getPackageArchiveInfo(apk.absolutePath, PackageManager.GET_SIGNATURES)
        }
    }

    @Suppress("DEPRECATION")
    private fun signerDigests(info: PackageInfo): Set<String> {
        if (Build.VERSION.SDK_INT < 28) {
            return info.signatures.orEmpty().mapTo(mutableSetOf()) { digest(it.toByteArray()) }
        }
        val signingInfo = info.signingInfo ?: return emptySet()
        return signingInfo.apkContentsSigners.mapTo(mutableSetOf()) { digest(it.toByteArray()) }
    }

    @Suppress("DEPRECATION")
    private fun signerHistoryDigests(info: PackageInfo): Set<String> {
        if (Build.VERSION.SDK_INT < 28) {
            return info.signatures.orEmpty().mapTo(mutableSetOf()) { digest(it.toByteArray()) }
        }
        val signingInfo = info.signingInfo ?: return emptySet()
        val signatures = if (signingInfo.hasPastSigningCertificates()) {
            signingInfo.signingCertificateHistory
        } else {
            signingInfo.apkContentsSigners
        }
        return signatures.mapTo(mutableSetOf()) { digest(it.toByteArray()) }
    }

    @Suppress("DEPRECATION")
    private fun hasCompatibleSigningIdentity(installed: PackageInfo, candidate: PackageInfo): Boolean {
        val installedCurrent = signerDigests(installed)
        val candidateCurrent = signerDigests(candidate)
        if (installedCurrent.isEmpty() || candidateCurrent.isEmpty()) return false
        if (Build.VERSION.SDK_INT < 28) return installedCurrent == candidateCurrent
        val eitherHasMultipleSigners = installed.signingInfo?.hasMultipleSigners() == true ||
            candidate.signingInfo?.hasMultipleSigners() == true
        return if (eitherHasMultipleSigners) {
            installedCurrent == candidateCurrent
        } else {
            signerHistoryDigests(candidate).containsAll(installedCurrent)
        }
    }

    private fun digest(bytes: ByteArray): String = MessageDigest.getInstance("SHA-256")
        .digest(bytes).joinToString("") { "%02X".format(it) }

    @Suppress("DEPRECATION")
    private fun buildOf(info: PackageInfo): Long = if (Build.VERSION.SDK_INT >= 28) {
        info.longVersionCode
    } else {
        info.versionCode.toLong()
    }
}
