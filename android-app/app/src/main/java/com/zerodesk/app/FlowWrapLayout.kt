package com.zerodesk.app

import android.content.Context
import android.util.AttributeSet
import android.view.View
import android.view.ViewGroup

/**
 * Lightweight centered flow layout for the remote HUD toolbar.
 * Automatically renders on a single sleek line in Landscape and wraps cleanly
 * into 2 (or more) balanced centered rows in Portrait without clipping or scrolling.
 */
class FlowWrapLayout @JvmOverloads constructor(
    context: Context,
    attrs: AttributeSet? = null,
    defStyleAttr: Int = 0
) : ViewGroup(context, attrs, defStyleAttr) {

    private val hGapPx: Int = (5f * resources.displayMetrics.density).toInt()
    private val vGapPx: Int = (5f * resources.displayMetrics.density).toInt()

    private class LineInfo(val views: MutableList<View> = mutableListOf(), var width: Int = 0, var height: Int = 0)

    override fun onMeasure(widthMeasureSpec: Int, heightMeasureSpec: Int) {
        val widthMode = MeasureSpec.getMode(widthMeasureSpec)
        val widthSize = MeasureSpec.getSize(widthMeasureSpec)
        val maxInnerW = if (widthMode == MeasureSpec.UNSPECIFIED) {
            Int.MAX_VALUE
        } else {
            (widthSize - paddingLeft - paddingRight).coerceAtLeast(1)
        }

        val childWSpec = if (widthMode == MeasureSpec.UNSPECIFIED) {
            MeasureSpec.makeMeasureSpec(0, MeasureSpec.UNSPECIFIED)
        } else {
            MeasureSpec.makeMeasureSpec(maxInnerW, MeasureSpec.AT_MOST)
        }
        val childHSpec = MeasureSpec.makeMeasureSpec(0, MeasureSpec.UNSPECIFIED)

        var maxLineW = 0
        var totalH = 0
        var curLineW = 0
        var curLineH = 0
        var curCount = 0

        for (i in 0 until childCount) {
            val child = getChildAt(i)
            if (child.visibility == View.GONE) continue
            child.measure(childWSpec, childHSpec)
            val cw = child.measuredWidth
            val ch = child.measuredHeight

            if (curCount > 0 && curLineW + hGapPx + cw > maxInnerW) {
                maxLineW = maxOf(maxLineW, curLineW)
                totalH += curLineH + vGapPx
                curLineW = cw
                curLineH = ch
                curCount = 1
            } else {
                if (curCount > 0) curLineW += hGapPx
                curLineW += cw
                curLineH = maxOf(curLineH, ch)
                curCount++
            }
        }

        if (curCount > 0) {
            maxLineW = maxOf(maxLineW, curLineW)
            totalH += curLineH
        }

        val desiredW = maxLineW + paddingLeft + paddingRight
        val desiredH = totalH + paddingTop + paddingBottom
        setMeasuredDimension(
            resolveSize(desiredW, widthMeasureSpec),
            resolveSize(desiredH, heightMeasureSpec)
        )
    }

    override fun onLayout(changed: Boolean, l: Int, t: Int, r: Int, b: Int) {
        val availW = ((r - l) - paddingLeft - paddingRight).coerceAtLeast(1)
        val lines = mutableListOf<LineInfo>()
        var cur = LineInfo()

        for (i in 0 until childCount) {
            val child = getChildAt(i)
            if (child.visibility == View.GONE) continue
            val cw = child.measuredWidth
            val ch = child.measuredHeight

            if (cur.views.isNotEmpty() && cur.width + hGapPx + cw > availW) {
                lines.add(cur)
                cur = LineInfo()
            }
            if (cur.views.isNotEmpty()) cur.width += hGapPx
            cur.views.add(child)
            cur.width += cw
            cur.height = maxOf(cur.height, ch)
        }
        if (cur.views.isNotEmpty()) lines.add(cur)

        var y = paddingTop
        for (line in lines) {
            var x = paddingLeft + ((availW - line.width) / 2).coerceAtLeast(0)
            for (child in line.views) {
                val cy = y + (line.height - child.measuredHeight) / 2
                child.layout(x, cy, x + child.measuredWidth, cy + child.measuredHeight)
                x += child.measuredWidth + hGapPx
            }
            y += line.height + vGapPx
        }
    }
}
