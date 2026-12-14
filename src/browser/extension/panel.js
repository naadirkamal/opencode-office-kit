import { capturePage, insertText } from "./page.js";

const HOST = "com.opencode.browser_panel";
const MAX_CHARS = 40000;
const AUTO = "Auto (free models)";
const $ = (id) => document.getElementById(id);
const log = $("log"), input = $("input"), model = $("model"), scope = $("scope");
const send = $("send"), apply = $("apply");

let port = null, busy = false, session = null, sessionModel = "", turn = 0;
let captured = null; // where the last shared text box is: { tabId, documentId, id }
let pending = null;  // the text waiting for Apply, with its own target

// Replies are always shown as plain text, so a reply cannot load images, links or scripts.
function say(kind, who, text) {
  const box = document.createElement("div");
  box.className = "msg " + kind;
  const name = document.createElement("b");
  name.textContent = who;
  const body = document.createElement("div");
  body.textContent = text.trim();
  box.append(name, body);
  log.append(box);
  log.scrollTop = log.scrollHeight;
}
const info = (text) => say("info", "Panel", text);

function setPending(value) {
  pending = value;
  apply.disabled = !value;
}

function hostProblem() {
  const e = chrome.runtime.lastError;
  return "Could not connect to OpenCode on this computer." + (e ? " " + e.message : "");
}

async function capture() {
  captured = null;
  if (scope.value === "none") return null;
  const [tab] = await chrome.tabs.query({ active: true, currentWindow: true });
  if (!tab) throw new Error("No tab is open.");
  const id = crypto.randomUUID();
  let result;
  try {
    [result] = await chrome.scripting.executeScript({
      target: { tabId: tab.id }, func: capturePage, args: [scope.value, id, MAX_CHARS],
    });
  } catch {
    throw new Error("OpenCode cannot read this tab yet. Click the OpenCode icon in the toolbar while this tab is open, then try again. " +
      "Browser settings pages and extension stores cannot be read. To chat without the page, choose \"Nothing (chat only)\".");
  }
  const page = result.result;
  if (!page) throw new Error("This page could not be read.");
  if (page.canInsert) captured = { tabId: tab.id, documentId: result.documentId, id };
  return page;
}

function buildPrompt(question, page) {
  const lines = [];
  if (page) {
    let data = `Title: ${page.title}\nAddress: ${page.address}\n\nSelected text:\n${page.selected || "(nothing selected)"}\n`;
    if (page.boxText) data += `\nText in the focused text box:\n${page.boxText}\n`;
    if (page.text) data += `\nPage text:\n${page.text}\n`;
    lines.push("<page>\n" + data.replace(/<\/page/gi, "< /page") + "\n</page>");
  } else {
    lines.push("No page content was shared.");
  }
  if (captured) {
    lines.push("The user's cursor is in a text box. If the user asks you to write or change text there, end the reply with one block exactly like this:\n" +
      "```browser-action\n{\"type\":\"insert_text\",\"text\":\"...\"}\n```\n" +
      "It replaces the text selected in the box, or inserts at the cursor if nothing is selected. " +
      "The user reviews it and presses Apply, so never say it is already done. Leave the block out otherwise.");
  } else {
    lines.push("There is no text box to write in, so do not propose changes to the page.");
  }
  lines.push("User's request (reply in the same language and script as this request, unless it asks for another language):\n" + question);
  return lines.join("\n\n");
}

function showReply(reply, complete, target) {
  const m = /```browser-action\s*([\s\S]*?)```/.exec(reply);
  const text = (m ? reply.replace(m[0], "") : reply).trim();
  if (text) say("ai", "OpenCode", text);
  if (!m || !complete) return;
  let action = null;
  try { action = JSON.parse(m[1]); } catch { /* reported below */ }
  if (!action || action.type !== "insert_text" || typeof action.text !== "string" || !action.text) {
    info("The AI's change was not in the right format, so Apply is off. Please ask again.");
  } else if (!target) {
    info("There was no text box to write in. Click in a text box on the page, then ask again.");
  } else {
    say("change", "Proposed text (press Apply to put it in the text box)", action.text);
    setPending({ text: action.text, target });
  }
}

function finish() {
  busy = false;
  send.textContent = "Send";
  const p = port;
  port = null;
  if (p) p.disconnect();
}

function stop(message) {
  turn++;
  finish();
  if (message) info(message);
}

async function ask() {
  const question = input.value.trim();
  if (!question || busy) return;
  const typed = model.value.trim();
  const name = typed === AUTO ? "auto" : typed;
  if (name && name !== "auto" && !/^[\w.-]+\/[\w./~:@#+-]+$/.test(name)) return info("The model name is not valid.");
  setPending(null);
  busy = true;
  const mine = ++turn;
  send.textContent = "Stop";

  let page;
  try {
    page = await capture();
  } catch (e) {
    if (mine === turn) { finish(); info(e.message); }
    return;
  }
  if (mine !== turn) return;

  const target = captured;
  const prompt = buildPrompt(question, page);
  say("you", "You", question);
  input.value = "";
  chrome.storage.local.set({ model: name });

  let reply = "", error = "", used = "", newChat = false;
  const p = port = chrome.runtime.connectNative(HOST);
  p.onMessage.addListener((m) => {
    if (mine !== turn) return;
    if (m.type === "text") reply += m.text + "\n";
    else if (m.type === "session") {
      session = m.id;
      sessionModel = used = m.model;
      newChat = m.newChat;
    }
    else if (m.type === "error") error = m.message;
    else if (m.type === "done") {
      finish();
      if (reply.trim()) {
        showReply(reply, !error, target);
        if (used) info("Model: " + used + (newChat ? "\nThe model changed, so earlier messages were not shared with it." : ""));
      }
      if (error) info(error);
      else if (!reply.trim()) info("OpenCode did not reply.");
    }
  });
  p.onDisconnect.addListener(() => {
    const problem = hostProblem();
    if (mine !== turn || !busy) return;
    finish();
    info(problem);
  });
  p.postMessage({ cmd: "run", model: name, session: session || "", sessionModel, prompt });
}

async function applyPending() {
  if (!pending) return;
  const { text, target } = pending;
  setPending(null);
  const [tab] = await chrome.tabs.query({ active: true, currentWindow: true });
  if (!tab || tab.id !== target.tabId) {
    return info("A different tab is open now, so nothing was changed. Go back to the first tab and ask again.");
  }
  try {
    const [r] = await chrome.scripting.executeScript({
      target: { tabId: target.tabId, documentIds: [target.documentId] }, func: insertText, args: [target.id, text],
    });
    info(r.result || "Text added. Nothing was submitted. To undo, click in the text box and press Ctrl+Z.");
  } catch {
    info("The page has changed or can no longer be accessed, so nothing was changed. Click the OpenCode icon and ask again.");
  }
}

function loadModels() {
  const p = chrome.runtime.connectNative(HOST);
  p.onMessage.addListener((m) => {
    if (m.type === "models") {
      $("models").replaceChildren(...[AUTO, ...m.names].map((n) => Object.assign(document.createElement("option"), { value: n })));
    } else if (m.type === "error") info(m.message);
    else if (m.type === "done") p.disconnect();
  });
  p.onDisconnect.addListener(() => { if (chrome.runtime.lastError) info(hostProblem()); });
  p.postMessage({ cmd: "models" });
}

send.addEventListener("click", () => (busy ? stop("Stopped.") : ask()));
apply.addEventListener("click", applyPending);
$("fresh").addEventListener("click", () => {
  stop();
  session = captured = null;
  sessionModel = "";
  setPending(null);
  log.replaceChildren();
  info("New chat started. The previous chat stays in OpenCode's history.");
});
input.addEventListener("keydown", (e) => {
  if (e.ctrlKey && e.key === "Enter" && !busy) { e.preventDefault(); ask(); }
});

const saved = await chrome.storage.local.get("model");
model.value = saved.model === undefined || saved.model === "auto" ? AUTO : saved.model;
say("ai", "OpenCode", "Hello! Ask about the selected text, or choose what to share above. To write in a text box, click in it first. Nothing on the page changes until you press Apply.");
loadModels();
