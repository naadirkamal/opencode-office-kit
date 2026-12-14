// These two functions run inside the web page. Each must be self-contained.

// Reads what the user chose to share and remembers the focused text box.
export function capturePage(scope, id, maxChars) {
  const secret = (el) => {
    const hint = [el.type, el.autocomplete, el.name, el.id, el.getAttribute("aria-label"), el.placeholder].join(" ");
    return /password|passwd|passcode|one-time|\botp|otp\b|\bpin\b|cc-|card.?(no|num)|cvv|cvc|security.?code/i.test(hint);
  };
  let el = document.activeElement;
  while (el && el.shadowRoot && el.shadowRoot.activeElement) el = el.shadowRoot.activeElement;

  const field = el && (el.tagName === "TEXTAREA" ||
    (el.tagName === "INPUT" && ["text", "search", "url", "tel", ""].includes(el.type)));
  const rich = el && el.isContentEditable;
  let target = null, selected = "", boxText = "";

  if (field && !el.readOnly && !el.disabled && !secret(el)) {
    target = { id, el, value: el.value, start: el.selectionStart, end: el.selectionEnd };
    selected = el.value.slice(target.start, target.end);
    boxText = el.value;
  } else if (rich && !secret(el)) {
    const s = getSelection();
    if (s.rangeCount && el.contains(s.getRangeAt(0).commonAncestorContainer)) {
      target = { id, el, value: el.textContent, range: s.getRangeAt(0).cloneRange() };
      boxText = el.innerText;
    }
  }
  if (!selected && !field) selected = String(getSelection());
  globalThis.__openCodeTarget = target;

  const cut = (t) => (t.length > maxChars ? t.slice(0, maxChars) + "\n(The rest was too long and is not included.)" : t);
  return {
    title: document.title.slice(0, 300),
    address: location.origin + location.pathname, // no query string: it can hold private data
    selected: cut(selected),
    text: scope === "page" ? cut(document.body ? document.body.innerText : "") : "",
    boxText: scope === "page" ? cut(boxText) : "",
    canInsert: Boolean(target),
  };
}

// Puts approved text in the remembered box, if that box has not changed. Never submits anything.
export function insertText(id, text) {
  const t = globalThis.__openCodeTarget;
  if (!t || t.id !== id) return "The text box for this reply is no longer available. Please ask again.";
  const changed = "The text box has changed since you asked, so nothing was changed. Please ask again.";
  if (!t.el.isConnected) return changed;

  if (t.range) {
    const r = t.range;
    if (t.el.textContent !== t.value || !t.el.contains(r.commonAncestorContainer)) return changed;
    t.el.focus();
    const s = getSelection();
    s.removeAllRanges();
    s.addRange(r);
    if (!document.execCommand("insertText", false, text)) return "This page did not accept the text. Nothing was changed.";
  } else {
    if (t.el.value !== t.value || t.el.readOnly || t.el.disabled) return changed;
    if (t.el.tagName === "INPUT") text = text.replace(/\s*[\r\n]+\s*/g, " ");
    t.el.focus();
    t.el.setSelectionRange(t.start, t.end);
    // execCommand keeps Ctrl+Z working; setRangeText is the fallback.
    if (!document.execCommand("insertText", false, text)) {
      t.el.setRangeText(text, t.start, t.end, "end");
      t.el.dispatchEvent(new InputEvent("input", { bubbles: true, inputType: "insertText", data: text }));
    }
  }
  globalThis.__openCodeTarget = null;
  return "";
}
