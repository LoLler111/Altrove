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
 * «Controlla aggiornamenti»: looks for a newer GitHub release only when asked, and opens its APK in the browser,
 * which downloads it and hands it to Android's installer. The app itself never downloads or installs APKs and has
 * no permission to install apps: Play Protect treats an app that installs other apps as suspicious.
 */
class UpdateController(private val context: Context) {
    private val scope = CoroutineScope(SupervisorJob() + Dispatchers.Main)
    private val updater = AppUpdater(BuildConfig.LATEST_RELEASE_URL)
    private val _state = MutableStateFlow<UpdateState>(UpdateState.None)
    private var release: AppRelease? = null

    val state: StateFlow<UpdateState> = _state

    /** Says what it found, also when there is nothing new or GitHub fails. */
    fun checkNow() {
        if (_state.value is UpdateState.Checking) return
        _state.value = UpdateState.Checking
        scope.launch {
            _state.value = try {
                val found = updater.findUpdate(BuildConfig.VERSION_NAME)
                release = found
                if (found == null) UpdateState.UpToDate else UpdateState.Available(found.version)
            } catch (e: IOException) {
                UpdateState.Failed("Controllo non riuscito: ${e.message ?: "nessuna risposta da GitHub"}")
            } catch (_: kotlinx.serialization.SerializationException) {
                UpdateState.Failed("Controllo non riuscito: risposta di GitHub non valida.")
            }
        }
    }

    /** The APK (or the release page) in the browser, which downloads it and offers to install it. */
    fun openInBrowser() {
        val url = release?.apkUrl ?: RELEASES_PAGE
        try {
            context.startActivity(Intent(Intent.ACTION_VIEW, Uri.parse(url)).addFlags(Intent.FLAG_ACTIVITY_NEW_TASK))
        } catch (_: ActivityNotFoundException) {
            _state.value = UpdateState.Failed("Nessun browser per aprire $url")
        }
    }

    private companion object {
        const val RELEASES_PAGE = "https://github.com/LoLler111/Altrove/releases/latest"
    }
}
