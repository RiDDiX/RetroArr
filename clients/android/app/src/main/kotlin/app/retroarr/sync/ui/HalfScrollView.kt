package app.retroarr.sync.ui

import android.content.Context
import android.util.AttributeSet
import android.widget.ScrollView

/**
 * As high as its content, but never so high that nothing is left for the list below it. While the keyboard takes its
 * part of the screen the list gets all that is left.
 */
class HalfScrollView(context: Context, attributes: AttributeSet) : ScrollView(context, attributes) {
    override fun onMeasure(width: Int, height: Int) {
        val available = MeasureSpec.getSize(height)
        val screen = resources.configuration.screenHeightDp * resources.displayMetrics.density
        val limit = if (available < screen * 2 / 3) 0 else available * 3 / 5
        super.onMeasure(width, MeasureSpec.makeMeasureSpec(limit, MeasureSpec.AT_MOST))
    }
}
