const viewerPresence = (() => {
  const count = document.getElementById("viewer-count");
  const storageKey = "cems-viewer-id";
  const viewerId = /^[0-9a-f]{32}$/;
  let pageId;

  function currentId() {
    try {
      const stored = localStorage.getItem(storageKey);
      if (viewerId.test(stored)) return stored;
    } catch { /* Use a per-page ID when storage is unavailable. */ }

    if (!pageId) {
      pageId = Array.from(crypto.getRandomValues(new Uint8Array(16)), byte => byte.toString(16).padStart(2, "0")).join("");
    }
    try { localStorage.setItem(storageKey, pageId); }
    catch { /* Keep using the in-memory ID. */ }
    return pageId;
  }

  return {
    headers() {
      return document.visibilityState === "visible" ? { "X-CEMS-Viewer": currentId() } : {};
    },
    render(value) {
      const text = Number.isInteger(value) && value >= 0 ? String(value) : "—";
      if (count.textContent !== text) count.textContent = text;
    },
  };
})();
