// Clicking the toolbar icon opens the panel. The click also gives the extension
// access to that one tab (the "activeTab" permission) until it moves to another site.
chrome.sidePanel.setPanelBehavior({ openPanelOnActionClick: false }).catch(() => {});
chrome.action.onClicked.addListener((tab) => {
  chrome.sidePanel.open({ windowId: tab.windowId }).catch((e) => console.error(e));
});
