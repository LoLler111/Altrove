package com.altrove.app.update

import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.withContext
import kotlinx.serialization.SerialName
import kotlinx.serialization.Serializable
import kotlinx.serialization.json.Json
import java.io.IOException
import java.net.HttpURLConnection
import java.net.URL

/** A GitHub release newer than this app, with the APK attached to it. */
data class AppRelease(val version: String, val apkUrl: String)

/**
 * Finds the latest release of the public repository and its APK, which the browser downloads (not the app).
 * The Windows app updates from the same releases, and both carry the same version number (version.txt).
 *
 * [releaseFolder] is GitHub's `releases/latest/download/` link, not the REST API: the API allows 60 requests an hour
 * per IP address without a token (shared by every device behind the same router), these file links have no such limit.
 * The version comes from the Velopack feed (`releases.win.json`) the Windows app reads too; the release workflow adds
 * the APK before the release stops being a draft, so the latest release always has one.
 * A folder holding the output of publish.ps1 (artifacts\releases), served over HTTP, works the same way.
 */
class AppUpdater(releaseFolder: String) {
    private val folder = releaseFolder.trimEnd('/') + "/"

    /** The latest release when it is newer than [currentVersion]; otherwise null. */
    suspend fun findUpdate(currentVersion: String): AppRelease? = withContext(Dispatchers.IO) {
        val connection = open(folder + FEED)
        try {
            // 404: no release published yet.
            if (connection.responseCode == 404) return@withContext null
            if (connection.responseCode != 200) throw IOException("GitHub ha risposto ${connection.responseCode}.")
            val latest = latestVersion(connection.inputStream.bufferedReader().use { it.readText() })
            if (latest == null || !isNewer(latest, currentVersion)) null else AppRelease(latest, folder + APK)
        } finally {
            connection.disconnect()
        }
    }

    private fun open(url: String) = (URL(url).openConnection() as HttpURLConnection).apply {
        connectTimeout = 15_000
        readTimeout = 60_000
        // latest/download/... redirects to the release's file, then to GitHub's file host.
        instanceFollowRedirects = true
        setRequestProperty("User-Agent", "Altrove-Android")
    }

    @Serializable
    private data class Feed(@SerialName("Assets") val assets: List<FeedAsset> = emptyList())

    @Serializable
    private data class FeedAsset(@SerialName("Version") val version: String, @SerialName("Type") val type: String = "")

    companion object {
        const val FEED = "releases.win.json"
        const val APK = "Altrove-android.apk"

        private val json = Json { ignoreUnknownKeys = true }

        /** Highest version of a full package in a Velopack feed (`releases.win.json`); null when it has none. */
        fun latestVersion(text: String): String? =
            json.decodeFromString(Feed.serializer(), text).assets
                .filter { it.type.equals("Full", ignoreCase = true) }
                .map { it.version }
                .reduceOrNull { best, v -> if (isNewer(v, best)) v else best }

        /** Compares dotted versions number by number: "0.10.0" is newer than "0.9.3". */
        fun isNewer(candidate: String, current: String): Boolean {
            val a = parts(candidate)
            val b = parts(current)
            for (i in 0 until maxOf(a.size, b.size)) {
                val diff = a.getOrElse(i) { 0 } - b.getOrElse(i) { 0 }
                if (diff != 0) return diff > 0
            }
            return false
        }

        // "1.2.3-beta" -> [1, 2, 3]; anything after a '-' or '+' is ignored.
        private fun parts(version: String): List<Int> =
            version.substringBefore('-').substringBefore('+').split('.').map { it.toIntOrNull() ?: 0 }
    }
}
