import { afterEach, describe, expect, it } from "vitest";
import { render } from "solid-js/web";
import Button from "./Button";

let dispose: (() => void) | undefined;

afterEach(() => {
  dispose?.();
  dispose = undefined;
  document.body.innerHTML = "";
});

describe("Button", () => {
  it("renders the shared ghost button classes and forwards attributes and clicks", () => {
    const host = document.createElement("div");
    document.body.appendChild(host);
    let clicks = 0;
    dispose = render(
      () => (
        <Button class="custom" aria-label="确认操作" onClick={() => clicks++}>
          确定
        </Button>
      ),
      host,
    );
    const button = host.querySelector("button")!;
    expect(button.className).toBe("btn btn-ghost custom");
    expect(button.getAttribute("aria-label")).toBe("确认操作");
    expect(button.textContent).toBe("确定");
    button.click();
    expect(clicks).toBe(1);
  });
});
