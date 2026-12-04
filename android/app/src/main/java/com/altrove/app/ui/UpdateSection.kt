package com.altrove.app.ui

import androidx.compose.foundation.layout.Arrangement
import androidx.compose.foundation.layout.Column
import androidx.compose.foundation.layout.fillMaxWidth
import androidx.compose.material3.Button
import androidx.compose.material3.OutlinedButton
import androidx.compose.material3.Text
import androidx.compose.runtime.Composable
import androidx.compose.runtime.collectAsState
import androidx.compose.runtime.getValue
import androidx.compose.ui.Modifier
import androidx.compose.ui.unit.dp
import androidx.compose.ui.unit.sp
import com.altrove.app.BuildConfig
import com.altrove.app.update.UpdateController
import com.altrove.app.update.UpdateState

/**
 * «Controlla aggiornamenti» for the menus: the installed version, a button that checks GitHub right away, and then
 * what it found, with the APK to download in the browser.
 */
@Composable
fun UpdateSection(updates: UpdateController, modifier: Modifier = Modifier) {
    val state by updates.state.collectAsState()
    Column(modifier.fillMaxWidth(), verticalArrangement = Arrangement.spacedBy(6.dp)) {
        Text("Versione installata: ${BuildConfig.VERSION_NAME}", color = AltroveColors.TextDim, fontSize = 13.sp)
        when (val s = state) {
            UpdateState.Checking -> Text("Controllo su GitHub…", color = AltroveColors.TextDim, fontSize = 13.sp)
            UpdateState.UpToDate -> Text("Hai già l'ultima versione.", color = AltroveColors.Online, fontSize = 13.sp)
            is UpdateState.Available -> Text(
                "È disponibile Altrove ${s.version}: il browser la sta scaricando. Apri il file scaricato per installarla.",
                color = AltroveColors.Accent,
                fontSize = 13.sp,
            )
            is UpdateState.Failed -> Text(s.message, color = AltroveColors.Danger, fontSize = 13.sp)
            UpdateState.None -> Unit
        }
        when (val s = state) {
            is UpdateState.Available ->
                Button(onClick = updates::openInBrowser, modifier = Modifier.fillMaxWidth()) { Text("Scarica di nuovo la ${s.version}") }
            else -> OutlinedButton(
                onClick = updates::checkNow,
                enabled = state != UpdateState.Checking,
                modifier = Modifier.fillMaxWidth(),
            ) { Text("Controlla aggiornamenti") }
        }
        if (state is UpdateState.Failed) {
            OutlinedButton(onClick = updates::openInBrowser, modifier = Modifier.fillMaxWidth()) { Text("Scarica l'ultima versione") }
        }
    }
}
