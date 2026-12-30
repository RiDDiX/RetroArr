package app.retroarr.sync.ui

import android.os.Bundle
import android.view.LayoutInflater
import android.view.View
import android.view.ViewGroup
import android.widget.Button
import android.widget.CheckBox
import android.widget.EditText
import android.widget.TextView
import app.retroarr.sync.R
import app.retroarr.sync.SyncException

/** A screen that is one column of texts, rows and buttons. */
abstract class Page(private val title: Int) : Screen() {
    private val column by lazy { findViewById<ViewGroup>(R.id.page) }

    protected var isBusy: Boolean
        get() = findViewById<View>(R.id.busy).visibility == View.VISIBLE
        set(value) {
            findViewById<View>(R.id.busy).visibility = if (value) View.VISIBLE else View.GONE
        }

    override fun onCreate(state: Bundle?) {
        super.onCreate(state)
        setContentView(R.layout.page)
        setTitle(title)
        findViewById<TextView>(R.id.title).setText(title)
        findViewById<View>(R.id.back).setOnClickListener { finish() }
    }

    override fun complain(e: SyncException) {
        isBusy = false
        super.complain(e)
    }

    /** Fills the column anew. The focus goes back to the element that has the same words. */
    protected fun show(content: () -> Unit) {
        val focused = column.focusedChild?.tag
        column.removeAllViews()
        content()
        if (focused != null) column.findViewWithTag<View>(focused)?.requestFocus()
    }

    protected fun heading(text: String) = add<TextView>(R.layout.heading).also { it.text = text }

    protected fun text(text: String, color: Int = R.color.text) = add<TextView>(R.layout.text).also {
        it.text = text
        it.setTextColor(getColor(color))
    }

    protected fun button(text: Int, primary: Boolean = false, onClick: (Button) -> Unit) =
        add<Button>(if (primary) R.layout.button_primary else R.layout.button).also {
            it.setText(text)
            it.tag = text
            it.setOnClickListener { _ -> onClick(it) }
        }

    protected fun row(name: String, state: String, color: Int = R.color.text_soft, onClick: () -> Unit) =
        add<View>(R.layout.row).also {
            it.findViewById<View>(R.id.chosen).visibility = View.GONE
            fill(it, name, state, color)
            it.setOnClickListener { onClick() }
        }

    protected fun toggle(name: String, state: String, on: Boolean, onChange: (Boolean) -> Unit) =
        add<View>(R.layout.row).also {
            val box = it.findViewById<CheckBox>(R.id.chosen)
            fill(it, name, state, R.color.text_soft)
            box.isChecked = on
            it.setOnClickListener {
                box.isChecked = !box.isChecked
                onChange(box.isChecked)
            }
        }

    private fun fill(row: View, name: String, state: String, color: Int) {
        row.tag = name
        row.findViewById<TextView>(R.id.name).text = name
        val second = row.findViewById<TextView>(R.id.state)
        second.text = state
        second.setTextColor(getColor(color))
        second.visibility = if (state.isEmpty()) View.GONE else View.VISIBLE
    }

    /** Its content survives a turn of the screen under its own [id]. */
    protected fun field(id: Int, label: Int, inputType: Int): EditText {
        val view = add<View>(R.layout.field)
        val field = view.findViewById<EditText>(R.id.field)
        field.id = id
        field.inputType = inputType
        view.findViewById<TextView>(R.id.label).also {
            it.setText(label)
            it.labelFor = id
        }
        return field
    }

    @Suppress("UNCHECKED_CAST")
    private fun <T : View> add(layout: Int): T {
        val view = LayoutInflater.from(this).inflate(layout, column, false)
        column.addView(view)
        return view as T
    }
}
