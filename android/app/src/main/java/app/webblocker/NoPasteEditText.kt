package app.webblocker

import android.content.Context
import android.graphics.Typeface
import android.text.Editable
import android.text.InputType
import android.text.TextWatcher
import android.view.ActionMode
import android.view.Menu
import android.view.MenuItem
import androidx.appcompat.widget.AppCompatEditText

/**
 * A text box for typing the challenge by hand: no paste menu, no keyboard suggestions or
 * swipe-typing, and any jump of more than one character at a time (a paste from the
 * keyboard's clipboard strip, say) is undone.
 */
class NoPasteEditText(context: Context) : AppCompatEditText(context) {
    private var last = ""
    private var restoring = false

    init {
        inputType = InputType.TYPE_CLASS_TEXT or
            InputType.TYPE_TEXT_VARIATION_VISIBLE_PASSWORD or
            InputType.TYPE_TEXT_FLAG_NO_SUGGESTIONS
        typeface = Typeface.MONOSPACE
        isLongClickable = false
        customSelectionActionModeCallback = NoMenu
        customInsertionActionModeCallback = NoMenu
        addTextChangedListener(object : TextWatcher {
            override fun beforeTextChanged(s: CharSequence?, start: Int, count: Int, after: Int) {}
            override fun onTextChanged(s: CharSequence?, start: Int, before: Int, count: Int) {}
            override fun afterTextChanged(s: Editable?) {
                if (restoring) return
                val now = s?.toString() ?: ""
                if (now.length - last.length > 1) {
                    restoring = true
                    setText(last)
                    setSelection(last.length)
                    restoring = false
                } else {
                    last = now
                }
            }
        })
    }

    override fun onTextContextMenuItem(id: Int): Boolean =
        if (id == android.R.id.paste || id == android.R.id.pasteAsPlainText) false
        else super.onTextContextMenuItem(id)

    private object NoMenu : ActionMode.Callback {
        override fun onCreateActionMode(mode: ActionMode?, menu: Menu?) = false
        override fun onPrepareActionMode(mode: ActionMode?, menu: Menu?) = false
        override fun onActionItemClicked(mode: ActionMode?, item: MenuItem?) = false
        override fun onDestroyActionMode(mode: ActionMode?) {}
    }
}
