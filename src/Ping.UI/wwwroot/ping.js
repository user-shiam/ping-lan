let followEnd = true, focusHandler, imageHandler, audio, seenHandler, leaveHandler, dotnet, keyHandler, clickHandler, dragHandler, dropHandler, pasteHandler, inputHandler, keyboardHandler;
let batches = [], sending = false;
export function initialize(reference) {
    dotnet = reference;
    keyHandler = e => {
        if ((e.ctrlKey || e.metaKey) && e.shiftKey && e.code === 'Space') { e.preventDefault(); dotnet.invokeMethodAsync('QuickShortcut'); }
        if ((e.ctrlKey || e.metaKey) && !e.shiftKey && e.key.toLowerCase() === 'k' && !document.querySelector('.modal-overlay')) { e.preventDefault(); document.querySelector('#search')?.focus(); }
        // Typing anywhere in a chat goes to the message box.
        if (e.key.length === 1 && e.key !== ' ' && !e.ctrlKey && !e.metaKey && !e.altKey && !document.querySelector('.modal-overlay') && !e.target.closest?.('input,textarea,select')) document.querySelector('#message-input')?.focus();
        // Dialogs sit above the details panel, so they close first.
        if (e.key === 'Escape') (document.querySelector('.approval .modal-close') || document.querySelector('.modal-close') || document.querySelector('.inspector-close'))?.click();
        if (e.key === 'Tab' && document.querySelector('.modal-overlay')) {
            const modal = document.querySelector('.modal-overlay:last-of-type .modal');
            const items = [...(modal?.querySelectorAll('button:not(:disabled),input,textarea,select,[tabindex="0"]') || [])];
            if (items.length && e.shiftKey && document.activeElement === items[0]) { e.preventDefault(); items.at(-1).focus(); }
            else if (items.length && !e.shiftKey && document.activeElement === items.at(-1)) { e.preventDefault(); items[0].focus(); }
        }
    };
    document.addEventListener('keydown', keyHandler);
    clickHandler = e => { const pick = e.target.closest?.('[data-pick]'); if (pick) pickFiles(pick.dataset.pick); };
    document.addEventListener('click', clickHandler);
    // Files can be dropped on any device, on an open chat, or anywhere else to choose a device afterwards.
    dragHandler = e => {
        if (!e.dataTransfer?.types.includes('Files')) return;
        e.preventDefault();
        if (blocked()) { e.dataTransfer.dropEffect = 'none'; return; }
        document.body.classList.add('files-over');
        markDrop(dropTarget(e));
    };
    dropHandler = e => {
        if (!e.dataTransfer?.types.includes('Files')) return;
        e.preventDefault(); const target = dropTarget(e); clearDrop();
        if (!blocked()) queueFiles(e.dataTransfer.files, target?.dataset.send || '');
    };
    // Office apps put a picture beside copied text. The text is what people mean to paste.
    pasteHandler = e => { if (e.clipboardData?.files.length && !e.clipboardData.types.includes('text/plain') && !blocked()) { e.preventDefault(); queueFiles(e.clipboardData.files, openChat()); } };
    inputHandler = e => { if(e.target.id === 'message-input') { e.target.style.height = 'auto'; e.target.style.height = Math.min(e.target.scrollHeight,160) + 'px'; } };
    seenHandler = () => { if (isVisible()) dotnet?.invokeMethodAsync('Seen'); };
    // Leaving the window without dropping must clear the drop overlay.
    leaveHandler = e => { if (!e.relatedTarget) clearDrop(); };
    document.addEventListener('dragleave', leaveHandler);
    // Images change the height after they load, so stay at the newest message if that is where the reader was.
    imageHandler = e => { const list = e.target.closest?.('#messages'); if (list && followEnd) list.scrollTop = list.scrollHeight; };
    document.addEventListener('load', imageHandler, true);
    // On narrow windows actions appear under the tapped message, which may be below the fold.
    focusHandler = e => { const row = e.target.closest?.('.message-row'); if (row) requestAnimationFrame(() => row.querySelector('.message-actions')?.scrollIntoView({ block: 'nearest' })); };
    document.addEventListener('focusin', focusHandler);
    window.addEventListener('focus', seenHandler);
    // A phone keyboard covers the page. Fit the app into what is left, so the chat stays in view.
    keyboardHandler = () => {
        const view = window.visualViewport, app = document.querySelector('.ping-app'); if (!app) return;
        document.documentElement.style.setProperty('--keyboard', Math.max(0, view.scale === 1 ? innerHeight - view.height : 0) + 'px');
        app.style.height = innerHeight - view.height > 80 && view.scale === 1 ? app.style.minHeight = view.height + 'px' : app.style.minHeight = '';
        window.scrollTo(0, 0); const list = document.querySelector('#messages'); if (list && followEnd) list.scrollTop = list.scrollHeight;
    };
    window.visualViewport?.addEventListener('resize', keyboardHandler);
    document.addEventListener('dragover',dragHandler); document.addEventListener('drop',dropHandler); document.addEventListener('paste',pasteHandler); document.addEventListener('input',inputHandler);
}
// Settings and pairing are not places to send from, so files are ignored there.
function blocked() { return !!document.querySelector('.modal-overlay') && !document.querySelector('.quick-modal'); }
function openChat() { const panel = document.querySelector('.main-panel'); return !document.querySelector('.modal-overlay') && panel?.getClientRects().length ? panel.dataset.send || '' : ''; }
function dropTarget(e) { return document.querySelector('.modal-overlay') ? null : e.target.closest?.('[data-send]'); }
function markDrop(target) { document.querySelectorAll('.drop-here').forEach(x => { if (x !== target) x.classList.remove('drop-here'); }); target?.classList.add('drop-here'); }
function clearDrop() { document.body.classList.remove('files-over'); markDrop(null); }
function pickFiles(target) {
    const input = document.createElement('input'); input.type = 'file'; input.multiple = true; input.hidden = true;
    input.addEventListener('change', () => { queueFiles(input.files, target); input.remove(); }); input.addEventListener('cancel', () => input.remove());
    document.body.append(input); input.click();
}
// Replacing the input's files would cut off a batch that is still being read, so batches take turns.
function queueFiles(files, target) { if (files.length) { batches.push({ files: [...files], target }); nextBatch(); } }
async function nextBatch() {
    const input = document.querySelector('#file-picker');
    if (sending || !batches.length || !input) return;
    sending = true; const { files, target } = batches.shift(), transfer = new DataTransfer();
    files.forEach(f => transfer.items.add(f));
    await dotnet.invokeMethodAsync('SetFileTarget', target);
    input.files = transfer.files; input.dispatchEvent(new Event('change', { bubbles: true }));
}
export function filesDone() { sending = false; nextBatch(); }
export function focusComposer() { if (matchMedia('(pointer: fine)').matches && !document.querySelector('.modal-overlay')) document.querySelector('#message-input')?.focus(); }
export function bindComposer() {
    const composer = document.querySelector('#message-input');
    if(composer && !composer.value) composer.style.height='auto';
    document.querySelectorAll('[data-enter-send]').forEach(box => { if (box.dataset.bound) return; box.dataset.bound = 'true'; box.addEventListener('keydown', e => { if (e.key === 'Enter' && !e.shiftKey && !e.isComposing && box.dataset.enterSend === 'true') e.preventDefault(); }); });
    const overlay = document.querySelector('.approval') || document.querySelector('.modal-overlay'); if(overlay && !overlay.dataset.focused) { overlay.dataset.focused='true'; (readyToSend(overlay) || overlay.querySelector('[data-autofocus]') || overlay.querySelector('input,textarea') || overlay.querySelector('button'))?.focus(); }
}
// On a phone the keyboard would cover the devices, and shared files only need a tap on one of them.
function readyToSend(overlay) { return matchMedia('(pointer: coarse)').matches && (overlay.querySelector('.forward-file') || overlay.querySelector('#quick-input')?.value) ? overlay.querySelector('.send-list button') : null; }
export function isVisible() { return document.visibilityState === 'visible' && document.hasFocus(); }
export function isWide() { return innerWidth > 740; }
// New arrivals only follow along when the reader is already near the end.
export function scrollMessages(force) {
    const list = document.getElementById('messages'); if (!list) return;
    const last = list.lastElementChild?.offsetHeight || 0;
    if (!list.dataset.watched) { list.dataset.watched = 'true'; list.addEventListener('scroll', () => followEnd = list.scrollHeight - list.scrollTop - list.clientHeight < 80); }
    if (force || list.scrollHeight - list.scrollTop - list.clientHeight < last + 160) { followEnd = true; list.scrollTop = list.scrollHeight; }
}
// Two soft sine drops, synthesised so there is no audio file to ship. Rising when sent, falling when received.
export function chirp(kind) {
    audio ??= new AudioContext();
    if (audio.state === 'suspended') audio.resume().catch(() => {});
    const notes = kind === 'send' ? [520, 780] : [880, 590];
    notes.forEach((pitch, i) => {
        const at = audio.currentTime + i * .085, tone = audio.createOscillator(), volume = audio.createGain();
        tone.frequency.setValueAtTime(pitch, at); tone.frequency.exponentialRampToValueAtTime(pitch * 1.12, at + .09);
        volume.gain.setValueAtTime(.0001, at); volume.gain.exponentialRampToValueAtTime(.07, at + .012); volume.gain.exponentialRampToValueAtTime(.0001, at + .2);
        tone.connect(volume).connect(audio.destination); tone.start(at); tone.stop(at + .22);
    });
}
export async function copy(value) { await navigator.clipboard.writeText(value); }
export function download(id) { const a=document.createElement('a'); a.href='/files/'+encodeURIComponent(id); a.download=''; document.body.append(a); a.click(); a.remove(); }
export function dispose() { window.visualViewport?.removeEventListener('resize',keyboardHandler); document.removeEventListener('keydown',keyHandler); document.removeEventListener('click',clickHandler); document.removeEventListener('dragover',dragHandler); document.removeEventListener('drop',dropHandler); document.removeEventListener('paste',pasteHandler); document.removeEventListener('input',inputHandler); window.removeEventListener('focus',seenHandler); document.removeEventListener('dragleave',leaveHandler); document.removeEventListener('load',imageHandler,true); document.removeEventListener('focusin',focusHandler); audio?.close(); audio=undefined; dotnet=null; }
