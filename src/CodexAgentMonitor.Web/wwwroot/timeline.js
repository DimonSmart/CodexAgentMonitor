const bindings = new WeakMap()

export function connectTimeline(chart, scale, dotnet) {
    if (!chart?.isConnected || !scale?.isConnected)
        return

    let timer
    let range
    function wheel(event) {
        if ((!event.ctrlKey && !event.shiftKey) || !event.target.closest(".activity-track"))
            return

        event.preventDefault()
        const bounds = scale.getBoundingClientRect()
        const fraction = Math.max(0, Math.min(1, (event.clientX - bounds.left) / bounds.width))
        const [from, to] = range ?? [Number(chart.dataset.from), Number(chart.dataset.to)]
        const duration = to - from
        if (event.ctrlKey) {
            const pivot = from + duration * fraction
            const width = Math.max(250, duration * Math.exp(Math.max(-100, Math.min(100, event.deltaY)) / 500))
            range = [pivot - width * fraction, pivot + width * (1 - fraction)]
        } else {
            const change = duration * (event.deltaX || event.deltaY) / 1000
            range = [from + change, to + change]
        }
        clearTimeout(timer)
        timer = setTimeout(() => {
            const [first, last] = range
            range = undefined
            dotnet.invokeMethodAsync("ShowClientRange", first, last)
        }, 80)
    }
    function updateCurrentTime() {
        const from = Number(chart.dataset.from), to = Number(chart.dataset.to)
        const x = (Date.now() - from) * 1000 / (to - from)
        chart.querySelectorAll(".current-time").forEach(line => {
            line.style.display = x >= 0 && x <= 1000 ? "" : "none"
            line.setAttribute("x1", x)
            line.setAttribute("x2", x)
        })
    }
    const observer = new MutationObserver(updateCurrentTime)
    observer.observe(chart, { childList: true, subtree: true, attributes: true, attributeFilter: ["data-from", "data-to"] })
    const clock = setInterval(updateCurrentTime, 1000)
    updateCurrentTime()
    chart.addEventListener("wheel", wheel, { passive: false })
    bindings.set(chart, () => {
        observer.disconnect()
        clearInterval(clock)
        chart.removeEventListener("wheel", wheel)
        clearTimeout(timer)
    })
}

export function disconnectTimeline(chart) {
    bindings.get(chart)?.()
    bindings.delete(chart)
}

export function scrollTimelineToRow(chart, row, rowHeight) {
    if (chart?.isConnected)
        chart.scrollTop = row * rowHeight
}

