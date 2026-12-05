import { el, json } from "./api.js";
import { sessionPath } from "./routes.js";

let linkRequest = 0;

export async function loadSessionLinks(harnessId) {
  const sequence = ++linkRequest;
  const items = await json("/sessions?harnessId=" + encodeURIComponent(harnessId));
  if (sequence !== linkRequest) return;
  const container = el("sessions");
  const existing = [...container.children];
  if (items.length === existing.length && items.every((item, index) =>
    existing[index].dataset.id === item.id && existing[index].dataset.title === item.title)) {
    items.forEach((item, index) => { existing[index].dataset.running = String(item.isRunning); });
    return;
  }
  const links = items.map(item => {
    const link = document.createElement("a");
    link.href = sessionPath(item.id, harnessId);
    const title = document.createElement("span");
    title.className = "session-title";
    title.textContent = item.title;
    const indicator = document.createElement("span");
    indicator.className = "session-activity";
    indicator.hidden = true;
    indicator.setAttribute("aria-hidden", "true");
    link.append(title, indicator);
    link.dataset.id = item.id;
    link.dataset.title = item.title;
    link.dataset.running = String(item.isRunning);
    return link;
  });
  container.replaceChildren(...links);
}
