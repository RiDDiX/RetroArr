package app.retroarr.sync.ui

import android.content.Intent
import android.graphics.Rect
import android.os.Bundle
import android.text.InputType
import android.view.View
import android.view.inputmethod.EditorInfo
import android.view.inputmethod.InputMethodManager
import android.widget.Button
import android.widget.EditText
import android.widget.TextView
import app.retroarr.sync.R

/** Address and code of the server. */
class PairActivity : Page(R.string.pair) {
    private lateinit var address: EditText
    private lateinit var code: EditText
    private lateinit var button: Button
    private lateinit var message: TextView

    override fun onCreate(state: Bundle?) {
        super.onCreate(state)
        text(getString(R.string.pair_help))
        address = field(R.id.address, R.string.address, InputType.TYPE_CLASS_TEXT or InputType.TYPE_TEXT_VARIATION_URI)
        address.imeOptions = EditorInfo.IME_ACTION_NEXT or EditorInfo.IME_FLAG_NO_EXTRACT_UI
        code = field(
            R.id.code, R.string.code,
            InputType.TYPE_CLASS_TEXT or InputType.TYPE_TEXT_FLAG_CAP_CHARACTERS or InputType.TYPE_TEXT_FLAG_NO_SUGGESTIONS,
        )
        // The keyboard must not learn the code either.
        code.imeOptions = EditorInfo.IME_ACTION_DONE or EditorInfo.IME_FLAG_NO_EXTRACT_UI or
            EditorInfo.IME_FLAG_NO_PERSONALIZED_LEARNING
        code.setOnEditorActionListener { _, _, _ -> true.also { pair() } }
        button = button(R.string.connect, primary = true) { pair() }
        message = text("", R.color.error)
        message.accessibilityLiveRegion = View.ACCESSIBILITY_LIVE_REGION_POLITE
        if (state == null) address.setText(graph.settings.server ?: "https://")
        address.requestFocus()
        address.setSelection(address.text.length)
    }

    private fun pair() {
        if (!button.isEnabled) return
        button.isEnabled = false
        isBusy = true
        message.text = ""
        // It would cover the answer.
        getSystemService(InputMethodManager::class.java).hideSoftInputFromWindow(button.windowToken, 0)
        val server = address.text.toString()
        val code = code.text.toString()
        remote({
            graph.library.pair(server, code)
            // This screen can be gone by now, and the main screen has to know.
            graph.progress.announce()
        }, failed = {
            isBusy = false
            button.isEnabled = true
            message.text = texts.problem(it.problem, it.detail)
            message.post { message.requestRectangleOnScreen(Rect(0, 0, message.width, message.height)) }
        }) {
            if (graph.settings.baseTree == null) startActivity(Intent(this, FoldersActivity::class.java))
            finish()
        }
    }
}
