import { el, json } from "./api.ts";
import { sessionPath } from "./routes.ts";

let linkRequest = 0;

export async function loadSessionLinks() {
  const sequence = ++linkRequest;
  const items = await json("/sessions");
  if (sequence !== linkRequest) return;
  const container = el("sessions");
  const existing = [...container.children];
  if (
    items.length === existing.length &&
    items.every(
      (item, index) =>
        existing[index].dataset.id === item.id &&
        existing[index].dataset.title === item.title &&
        existing[index].dataset.pending === (item.pendingInteraction ?? ""),
    )
  ) {
    items.forEach((item, index) => {
      existing[index].dataset.running = String(item.isRunning);
    });
    return;
  }
  const links = items.map((item) => {
    const link = document.createElement("a");
    link.href = sessionPath(item.id);
    const title = document.createElement("span");
    title.className = "session-title";
    title.textContent = item.title;
    const indicator = document.createElement("span");
    indicator.className = "session-activity";
    indicator.hidden = true;
    indicator.setAttribute("aria-hidden", "true");
    link.append(title, indicator);
    link.dataset.pending = item.pendingInteraction ?? "";
    if (item.pendingInteraction) {
      const pending = document.createElement("small");
      pending.textContent = item.pendingInteraction === "question" ? "待回答" : "待审批";
      link.append(pending);
    }
    link.dataset.id = item.id;
    link.dataset.title = item.title;
    link.dataset.running = String(item.isRunning);
    return link;
  });
  container.replaceChildren(...links);
}
