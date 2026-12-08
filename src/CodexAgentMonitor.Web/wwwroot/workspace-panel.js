const bindings = new WeakMap()

export function connectPanel(panel, dotnet, direction) {
    const handle = panel.querySelector(".panel-handle")
    const min = Number(handle.getAttribute("aria-valuemin"))
    const max = Number(handle.getAttribute("aria-valuemax"))
    const events = new AbortController()
    const options = { signal: events.signal }
    let drag
    let saving = false

    async function save(width) {
        saving = true
        try {
            await dotnet.invokeMethodAsync("ResizePanel", width)
        } finally {
            panel.style.removeProperty("--drag-width")
            panel.classList.remove("resizing")
            saving = false
        }
    }

    handle.addEventListener("pointerdown", event => {
        if (event.button !== 0 || drag || saving)
            return

        drag = { id: event.pointerId, start: event.clientX, width: Math.round(panel.getBoundingClientRect().width) }
        handle.focus()
        handle.setPointerCapture(event.pointerId)
        panel.classList.add("resizing")
        event.preventDefault()
    }, options)

    handle.addEventListener("pointermove", event => {
        if (event.pointerId === drag?.id) {
            const available = Math.max(min, Math.floor(panel.parentElement.clientWidth * .32))
            const width = Math.min(max, available, Math.max(min, Math.round(drag.width + direction * (event.clientX - drag.start))))
            drag.preview = width
            panel.style.setProperty("--drag-width", `${width}px`)
        }
    }, options)

    handle.addEventListener("pointerup", event => {
        if (event.pointerId !== drag?.id)
            return

        const width = drag.preview
        drag = undefined
        if (width === undefined)
            panel.classList.remove("resizing")
        else
            void save(width)
    }, options)

    function cancel(event) {
        if (event.pointerId !== drag?.id)
            return

        drag = undefined
        panel.style.removeProperty("--drag-width")
        panel.classList.remove("resizing")
    }

    handle.addEventListener("pointercancel", cancel, options)
    handle.addEventListener("lostpointercapture", cancel, options)
    handle.addEventListener("keydown", event => {
        const width = Math.round(panel.getBoundingClientRect().width)
        let next
        switch (event.key) {
            case "ArrowLeft": next = width - direction * 16; break
            case "ArrowRight": next = width + direction * 16; break
            case "Home": next = min; break
            case "End": next = max; break
            default: return
        }

        event.preventDefault()
        if (!saving && !drag)
            void save(Math.max(min, Math.min(max, next)))
    }, options)

    bindings.set(panel, events)
}

export function disconnectPanel(panel) {
    bindings.get(panel)?.abort()
    bindings.delete(panel)
}
