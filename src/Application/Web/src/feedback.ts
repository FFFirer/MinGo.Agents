export function setFeedback(element, message, state = message ? "info" : "") {
  const status = element.querySelector('[role="status"]');
  const alert = element.querySelector('[role="alert"]');
  const region = state === "error" || state === "warning" ? alert : status;
  const inactive = region === status ? alert : status;
  inactive.textContent = "";
  element.dataset.state = state;
  region.textContent = message;
}

let nextValidationId = 0;

export function showFieldValidation(form) {
  const messages = new WeakMap();
  form.addEventListener(
    "invalid",
    (event) => {
      const control = event.target;
      let message = messages.get(control);
      if (!message) {
        message = document.createElement("small");
        message.id = "field-error-" + ++nextValidationId;
        message.className = "field-error";
        messages.set(control, message);
        control.after(message);
      }
      const descriptions = new Set(
        control.getAttribute("aria-describedby")?.split(/\s+/).filter(Boolean),
      );
      descriptions.add(message.id);
      control.setAttribute("aria-describedby", [...descriptions].join(" "));
      control.setAttribute("aria-invalid", "true");
      message.textContent = control.validationMessage;
      message.hidden = false;
    },
    true,
  );
  form.addEventListener("input", (event) => {
    const control = event.target;
    const message = messages.get(control);
    if (!message) return;
    if (!control.validity.valid) {
      message.textContent = control.validationMessage;
      return;
    }
    message.hidden = true;
    control.removeAttribute("aria-invalid");
    const descriptions = control
      .getAttribute("aria-describedby")
      .split(/\s+/)
      .filter((id) => id !== message.id);
    if (descriptions.length)
      control.setAttribute("aria-describedby", descriptions.join(" "));
    else control.removeAttribute("aria-describedby");
  });
}
