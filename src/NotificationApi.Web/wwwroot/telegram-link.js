// The Telegram link panel on the contact page (spec §6 "Linking"): Copy, and a check every 2 s that switches the
// panel to "Linked" once the person has pressed Start. Plain JS (spec §10); URLs are relative to <base href>, so
// they work under the Ingress path. Stops when the panel leaves the page, the link is used, expires or is replaced.
(() => {
  "use strict";
  const panel = document.querySelector("[data-telegram-link]");
  if (!panel) {
    return;
  }

  const url = panel.querySelector("[data-telegram-link-url]");
  const copy = panel.querySelector("[data-copy]");
  if (url && copy) {
    copy.addEventListener("click", async () => {
      try {
        await navigator.clipboard.writeText(url.value);
      } catch {
        // The clipboard API can be blocked in the Ingress iframe: fall back to selecting the text.
        url.focus();
        url.select();
        document.execCommand("copy");
      }
      copy.textContent = "Copied";
      setTimeout(() => { copy.textContent = "Copy"; }, 2000);
    });
  }

  const show = (name) => {
    for (const part of panel.querySelectorAll("[data-while-pending]")) {
      part.hidden = true;
    }
    const message = panel.querySelector(`[data-when="${name}"]`);
    if (message) {
      message.hidden = false;
    }
  };

  const statusUrl = new URL(panel.dataset.statusUrl, document.baseURI);
  const timer = setInterval(async () => {
    if (!document.body.contains(panel)) {
      clearInterval(timer);
      return;
    }
    try {
      const response = await fetch(statusUrl, { headers: { Accept: "application/json" }, cache: "no-store", credentials: "same-origin" });
      if (response.status === 404) {
        clearInterval(timer);
        show("replaced");
        return;
      }
      if (!response.ok) {
        return;
      }
      const status = await response.json();
      if (status.state === "linked" || status.state === "expired") {
        clearInterval(timer);
        show(status.state);
      }
    } catch {
      // Offline for a moment: try again on the next tick.
    }
  }, 2000);
})();
