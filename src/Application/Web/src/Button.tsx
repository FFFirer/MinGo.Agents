import { JSX, splitProps } from "solid-js";
export default function Button(
  props: JSX.ButtonHTMLAttributes<HTMLButtonElement>,
) {
  const [local, rest] = splitProps(props, ["class", "children"]);
  return (
    <button {...rest} class={"btn btn-ghost " + (local.class ?? "")}>
      {local.children}
    </button>
  );
}
