import { createViewState, effect } from "./view-state.ts";
import { createEffect, onCleanup, Show, For } from "solid-js";

import AgentMessage from "./AgentMessage.tsx";
export default function Transcript(props: {
  messages: import("./types.ts").Message[];
}) {
  const { raw, state } = createViewState();
  const tick = () => Promise.resolve();

  return (
    <>
      {" "}
      <For each={props.messages}>
        {(message) => {
          return (
            <>
              <AgentMessage tools={[]} {...message}></AgentMessage>
            </>
          );
        }}
      </For>
    </>
  );
}
