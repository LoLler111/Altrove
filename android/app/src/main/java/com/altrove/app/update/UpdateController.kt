package com.altrove.app.update

import android.content.ActivityNotFoundException
import android.content.Context
import android.content.Intent
import android.net.Uri
import com.altrove.app.BuildConfig
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.SupervisorJob
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.StateFlow
import kotlinx.coroutines.launch
import java.io.IOException

sealed interface UpdateState {
    data object None : UpdateState
    /** Looking for a newer release. */
    data object Checking : UpdateState
    /** This is already the latest release. */
    data object UpToDate : UpdateState
    data class Available(val version: String) : UpdateState
    data class Failed(val message: String) : UpdateState
}

/**
 * «Controlla aggiornamenti»: looks for a newer GitHub release only when asked and, if there is one, opens the direct
 * link to its APK in the browser, which downloads it at once and hands it to Android's installer. The app itself never downloads or installs APKs and has
 * no permission to install apps: Play Protect treats an app that installs other apps as suspicious.
 */
class UpdateController(private val context: Context) {
    private val scope = CoroutineScope(SupervisorJob() + Dispatchers.Main)
    private val updater = AppUpdater(BuildConfig.LATEST_RELEASE_URL)
    private val _state = MutableStateFlow<UpdateState>(UpdateState.None)
    private var release: AppRelease? = null

    val state: StateFlow<UpdateState> = _state

    /** Says what it found, also when there is nothing new or GitHub fails; a newer APK starts downloading at once. */
    fun checkNow() {
        if (_state.value is UpdateState.Checking) return
        _state.value = UpdateState.Checking
        scope.launch {
            val found = try {
                updater.findUpdate(BuildConfig.VERSION_NAME)
            } catch (e: IOException) {
                _state.value = UpdateState.Failed("Controllo non riuscito: ${e.message ?: "nessuna risposta da GitHub"}")
                return@launch
            } catch (_: kotlinx.serialization.SerializationException) {
                _state.value = UpdateState.Failed("Controllo non riuscito: risposta di GitHub non valida.")
                return@launch
            }
            release = found
            if (found == null) {
                _state.value = UpdateState.UpToDate
            } else {
                _state.value = UpdateState.Available(found.version)
                openInBrowser(found.apkUrl)
            }
        }
    }

    /** The direct link to the APK in the browser, which downloads it and offers to install it. */
    fun openInBrowser() = openInBrowser(release?.apkUrl ?: LATEST_APK)

    private fun openInBrowser(url: String) {
        try {
            context.startActivity(Intent(Intent.ACTION_VIEW, Uri.parse(url)).addFlags(Intent.FLAG_ACTIVITY_NEW_TASK))
        } catch (_: ActivityNotFoundException) {
            _state.value = UpdateState.Failed("Nessun browser per aprire $url")
        }
    }

    private companion object {
        // GitHub's direct link to a file of the latest release: also when the check failed.
        const val LATEST_APK = "https://github.com/LoLler111/Altrove/releases/latest/download/Altrove-android.apk"
    }
}
