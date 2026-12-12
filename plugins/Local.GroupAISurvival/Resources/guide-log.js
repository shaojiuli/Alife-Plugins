(() => {
    const streams = window.__alifeGuideLog?.streams ?? new Map();
    const nearBottom = area => area.scrollHeight - area.scrollTop - area.clientHeight < 48;
    function pin(s, value) {
        s.pinned = value;
        s.root.dataset.atBottom = value ? 'true' : 'false';
        s.area.style.overflowAnchor = value ? 'none' : 'auto';
    }
    function anchor(s) {
        const top = s.area.getBoundingClientRect().top;
        const node = Array.from(s.content.children).find(n => n.getBoundingClientRect().bottom > top + 1);
        s.anchor = node ? { node, offset: node.getBoundingClientRect().top - top } : null;
    }
    function move(s, target) {
        if (Math.abs(s.area.scrollTop - target) < 1) return;
        s.area.scrollTop = target;
        s.programmaticTop = s.area.scrollTop;
        s.lastTop = s.area.scrollTop;
    }
    function update(s) {
        if (s.frame) return;
        s.frame = requestAnimationFrame(() => {
            s.frame = 0;
            if (s.pinned) move(s, s.area.scrollHeight - s.area.clientHeight);
            else if (s.anchor?.node.isConnected && s.content.contains(s.anchor.node)) {
                // Keyed rows preserve the visible line even when old rows leave the 100-line window.
                const offset = s.anchor.node.getBoundingClientRect().top - s.area.getBoundingClientRect().top;
                move(s, s.area.scrollTop + offset - s.anchor.offset);
            }
            anchor(s);
        });
    }
    function release(s) {
        s.controller.abort();s.observer.disconnect();s.resize.disconnect();
        if (s.frame) cancelAnimationFrame(s.frame);
    }
    function setup(rootId, areaId) {
        const root = document.getElementById(rootId), area = document.getElementById(areaId);
        const content = area?.querySelector('.sg-log-content');
        if (!root || !area || !content) return;
        const old = streams.get(areaId);
        if (old?.area === area && old.content === content) return;
        const pinned = old?.pinned ?? true, top = old?.area.scrollTop ?? 0;
        if (old) release(old);
        const s = {root,area,content,pinned,frame:0,programmaticTop:null,lastTop:area.scrollTop,
            anchor:null,controller:new AbortController()};
        s.observer = new MutationObserver(() => update(s));
        s.resize = new ResizeObserver(() => update(s));
        area.addEventListener('scroll', () => {
            const top = area.scrollTop;
            if (Math.abs(top - s.lastTop) < 1) return;
            s.lastTop = top;
            if (s.programmaticTop !== null && Math.abs(top - s.programmaticTop) < 1) {
                s.programmaticTop = null;anchor(s);return;
            }
            s.programmaticTop = null;
            pin(s,nearBottom(area));anchor(s);
        }, {passive:true,signal:s.controller.signal});
        s.observer.observe(content,{childList:true,subtree:true,characterData:true});
        s.resize.observe(content);s.resize.observe(area);
        streams.set(areaId,s);pin(s,pinned);
        move(s,pinned ? area.scrollHeight-area.clientHeight : top);anchor(s);
    }
    function latest(areaId) {
        const s=streams.get(areaId);if(!s)return;
        pin(s,true);move(s,s.area.scrollHeight-s.area.clientHeight);anchor(s);
    }
    function dispose(areaId) {
        const s=streams.get(areaId);if(!s)return;
        release(s);streams.delete(areaId);
    }
    window.__alifeGuideLog={streams,setup,latest,dispose};
})();
