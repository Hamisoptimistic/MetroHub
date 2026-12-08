// MetroHub Companion Background Service Worker
const PORTS = [48842, 48843, 48844, 48845, 48846];
const CLIENT_HEADER = 'BrowserExtension';

function setupContextMenus() {
  chrome.contextMenus.removeAll(() => {
    const items = [
      { id: 'metrohub-pin-page', title: 'Pin Page to Canvas', contexts: ['page'] },
      { id: 'metrohub-sync-page', title: 'Send Page to Phone', contexts: ['page'] },
      { id: 'metrohub-pin-link', title: 'Pin Link to Canvas', contexts: ['link'] },
      { id: 'metrohub-sync-link', title: 'Send Link to Phone', contexts: ['link'] },
      { id: 'metrohub-pin-note', title: 'Save Note to Canvas', contexts: ['selection'] },
      { id: 'metrohub-sync-text', title: 'Send Text to Phone', contexts: ['selection'] },
      { id: 'metrohub-pin-image', title: 'Pin Image to Canvas', contexts: ['image'] },
      { id: 'metrohub-sync-image', title: 'Send Image to Phone', contexts: ['image'] }
    ];
    for (const item of items) {
      chrome.contextMenus.create(item);
    }
  });
}

chrome.runtime.onInstalled.addListener(() => {
  setupContextMenus();
});

chrome.contextMenus.onClicked.addListener(async (info, tab) => {
  const selection = (info.selectionText || '').trim();
  const pageUrl = tab?.url || info.pageUrl || null;

  switch (info.menuItemId) {
    case 'metrohub-pin-page':
      if (tab?.url) await pinTile({ url: tab.url, title: tab.title });
      break;
    case 'metrohub-sync-page':
      if (tab?.url) await sendToPhone({ url: tab.url, title: tab.title || null });
      break;
    case 'metrohub-pin-link':
      if (info.linkUrl) await pinTile({ url: info.linkUrl, title: info.linkText || null });
      break;
    case 'metrohub-sync-link':
      if (info.linkUrl) await sendToPhone({ url: info.linkUrl, title: info.linkText || null });
      break;
    case 'metrohub-pin-note':
      if (selection) await pinTile({ note: selection.slice(0, 4000), url: pageUrl, title: tab?.title || null });
      break;
    case 'metrohub-sync-text':
      if (selection) await sendToPhone({ text: selection.slice(0, 4096), url: pageUrl, title: tab?.title || null });
      break;
    case 'metrohub-pin-image':
      if (info.srcUrl) await pinTile({ thumbnailUrl: info.srcUrl, url: pageUrl, title: tab?.title || 'Pinned Image' });
      break;
    case 'metrohub-sync-image':
      if (info.srcUrl) await sendToPhone({ imageUrl: info.srcUrl, url: pageUrl, title: tab?.title || null });
      break;
  }
});

chrome.commands.onCommand.addListener(async (command) => {
  console.log('[MetroHub Background] Keyboard command triggered:', command);
  if (command === 'pin_tab') {
    const [tab] = await chrome.tabs.query({ active: true, currentWindow: true });
    if (tab && tab.url) {
      await pinTile({ url: tab.url, title: tab.title });
    }
  }
});

async function postToCompanion(endpoint, payload) {
  const port = await getActivePort();
  if (!port) {
    console.error(`[MetroHub Background] Request to ${endpoint} failed: No active MetroHub port found.`);
    flashBadge('ERR', '#E81123');
    return null;
  }

  try {
    const res = await fetch(`http://127.0.0.1:${port}${endpoint}`, {
      method: 'POST',
      headers: {
        'Content-Type': 'application/json',
        'X-MetroHub-Client': CLIENT_HEADER
      },
      body: JSON.stringify(payload)
    });
    const data = await res.json().catch(() => ({}));
    return { status: res.status, ok: res.ok, data };
  } catch (err) {
    console.error(`[MetroHub Background] Network error calling ${endpoint}:`, err);
    flashBadge('ERR', '#E81123');
    return null;
  }
}

async function pinTile({ url = null, title = null, note = null, thumbnailUrl = null, spanX = 2, spanY = 2 } = {}) {
  const result = await postToCompanion('/api/tiles', { url, title, note, thumbnailUrl, spanX, spanY });
  if (!result) return;

  if (result.ok && result.data.success) {
    if (result.data.duplicate) {
      flashBadge('DUP', '#F39C12');
    } else {
      flashBadge('OK', '#2ECC71');
    }
  } else {
    console.error(`[MetroHub Background] Pin rejected (HTTP ${result.status}):`, result.data.error || result.data.message || 'Unknown error');
    flashBadge('ERR', '#E81123');
  }
}

async function sendToPhone({ text = null, url = null, title = null, imageUrl = null } = {}) {
  const result = await postToCompanion('/api/metrosync', { text, url, title, imageUrl });
  if (!result) return;

  if (result.ok && result.data.success) {
    flashBadge('OK', '#2ECC71');
  } else if (result.status === 409) {
    console.warn('[MetroHub Background] MetroSync is not paired.');
    flashBadge('PAIR', '#F39C12');
  } else {
    console.error(`[MetroHub Background] MetroSync rejected (HTTP ${result.status}):`, result.data.error || result.data.message || 'Unknown error');
    flashBadge('ERR', '#E81123');
  }
}

async function pinUrl(url, title) {
  return pinTile({ url, title });
}

async function getActivePort() {
  try {
    const cached = await chrome.storage.local.get('metrohub_active_port');
    if (cached && cached.metrohub_active_port) {
      if (await probePort(cached.metrohub_active_port, 250)) {
        return cached.metrohub_active_port;
      }
    }
  } catch { }

  const probePromises = PORTS.map(async (port) => {
    const ok = await probePort(port, 350);
    if (ok) return port;
    throw new Error('offline');
  });

  try {
    const foundPort = await Promise.any(probePromises);
    try {
      await chrome.storage.local.set({ metrohub_active_port: foundPort });
    } catch { }
    return foundPort;
  } catch {
    return null;
  }
}

async function probePort(port, timeoutMs = 350) {
  try {
    const controller = new AbortController();
    const timer = setTimeout(() => controller.abort(), timeoutMs);
    const res = await fetch(`http://127.0.0.1:${port}/api/health`, {
      method: 'GET',
      headers: { 'X-MetroHub-Client': CLIENT_HEADER },
      signal: controller.signal
    });
    clearTimeout(timer);
    if (res.ok) {
      const data = await res.json();
      return data.app === 'MetroHub';
    }
  } catch { }
  return false;
}

function flashBadge(text, color) {
  chrome.action.setBadgeText({ text });
  chrome.action.setBadgeBackgroundColor({ color });
  setTimeout(() => {
    chrome.action.setBadgeText({ text: '' });
  }, 2500);
}
