package com.altrove.app

import com.altrove.app.update.AppUpdater
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertNull
import org.junit.Assert.assertTrue
import org.junit.Test

class AppUpdaterTest {
    // Same shape as the releases.win.json that vpk writes (only the fields read here, plus unknown ones).
    private fun feed(vararg assets: Pair<String, String>) = assets.joinToString(",", """{"Assets":[""", "]}") { (version, type) ->
        """{"PackageId":"Altrove","Version":"$version","Type":"$type","FileName":"Altrove-$version-${type.lowercase()}.nupkg","Size":1}"""
    }

    @Test
    fun latest_version_is_the_highest_full_package() {
        assertEquals("0.7.3", AppUpdater.latestVersion(feed("0.7.3" to "Full", "0.7.3" to "Delta")))
        assertEquals("0.10.0", AppUpdater.latestVersion(feed("0.9.3" to "Full", "0.10.0" to "Full", "0.8.0" to "Full")))
        assertEquals("0.7.2", AppUpdater.latestVersion(feed("0.7.2" to "Full", "0.7.3" to "Delta")))
    }

    @Test
    fun feed_without_full_packages_has_no_version() {
        assertNull(AppUpdater.latestVersion(feed()))
        assertNull(AppUpdater.latestVersion(feed("0.7.3" to "Delta")))
        assertNull(AppUpdater.latestVersion("{}"))
    }

    @Test
    fun versions_compare_by_number() {
        assertTrue(AppUpdater.isNewer("0.10.0", "0.9.3"))
        assertTrue(AppUpdater.isNewer("1.0", "0.99.99"))
        assertFalse(AppUpdater.isNewer("0.2.0-beta", "0.2.0"))
        assertFalse(AppUpdater.isNewer("0.2", "0.2.0"))
    }
}
