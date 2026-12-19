import { describe, expect, it } from "vitest";
import { setFeedback } from "./feedback";

describe("feedback", () => {
  it("routes info and error messages to status and alert regions", () => {
    const host = document.createElement("div");
    host.innerHTML = '<p role="status"></p><p role="alert"></p>';
    setFeedback(host, "已保存", "info");
    expect(host.dataset.state).toBe("info");
    expect(host.querySelector('[role="status"]')!.textContent).toBe("已保存");
    expect(host.querySelector('[role="alert"]')!.textContent).toBe("");
    setFeedback(host, "保存失败", "error");
    expect(host.dataset.state).toBe("error");
    expect(host.querySelector('[role="status"]')!.textContent).toBe("");
    expect(host.querySelector('[role="alert"]')!.textContent).toBe("保存失败");
  });
});
