import ".."
import QtQuick
import QtQuick.Window

// Extremely constrained surfaces retain readable metrics and scroll rather
// than shrinking forever. Ordinary surfaces have no extra scrollable extent.
Rectangle {
  id: root
  property real requestedWidth: width
  property real requestedHeight: height
  default property alias content: canvas.data

  // Keep the stationary rounded frame outside a constrained scrolling canvas.
  // This inset is the smallest rectangle wholly inside the rounded corners;
  // it also works with the software renderer, without a shader mask.
  readonly property real frameInset: root.requestedWidth > root.width || root.requestedHeight > root.height
    ? Math.max(root.border.width, Math.ceil(root.radius * (1 - Math.SQRT1_2))) : 0
  property bool revealPending: false
  function scheduleReveal() { revealPending = true }
  function revealCurrentFocus() {
    if (root.Window.window) root.reveal(root.Window.window.activeFocusItem)
  }

  function reveal(item) {
    if (!viewport.interactive || !item || !item.activeFocus) return
    let ancestor = item
    while (ancestor && ancestor !== canvas) ancestor = ancestor.parent
    if (!ancestor) return

    const point = item.mapToItem(canvas, 0, 0)
    if (point.x < viewport.contentX) viewport.contentX = point.x
    else if (point.x + item.width > viewport.contentX + viewport.width)
      viewport.contentX = point.x + item.width - viewport.width
    if (point.y < viewport.contentY) viewport.contentY = point.y
    else if (point.y + item.height > viewport.contentY + viewport.height)
      viewport.contentY = point.y + item.height - viewport.height
    viewport.contentX = Math.max(0, Math.min(viewport.contentX, viewport.contentWidth - viewport.width))
    viewport.contentY = Math.max(0, Math.min(viewport.contentY, viewport.contentHeight - viewport.height))
  }

  property Flickable viewport: Flickable {
    id: viewport
    parent: root
    anchors.fill: parent
    anchors.margins: root.frameInset
    clip: true
    contentWidth: Math.max(width, root.requestedWidth)
    contentHeight: Math.max(height, root.requestedHeight)
    boundsBehavior: Flickable.StopAtBounds
    interactive: contentWidth > width || contentHeight > height
    onWidthChanged: root.scheduleReveal()
    onHeightChanged: root.scheduleReveal()
    onContentWidthChanged: root.scheduleReveal()
    onContentHeightChanged: root.scheduleReveal()
    onInteractiveChanged: {
      if (!interactive) { contentX = 0; contentY = 0 }
      root.scheduleReveal()
    }

    Item {
      id: canvas
      width: viewport.contentWidth
      height: viewport.contentHeight
    }
  }

  property Connections focusEvents: Connections {
    target: root.visible && viewport.interactive ? root.Window.window : null
    function onActiveFocusItemChanged() { root.reveal(root.Window.window.activeFocusItem) }
  }

  property Connections animationEvents: Connections {
    target: root.visible && root.revealPending ? root.Window.window : null
    function onAfterAnimating() {
      if (!root.revealPending) return
      root.revealPending = false
      Qt.callLater(root.revealCurrentFocus)
    }
  }
}
