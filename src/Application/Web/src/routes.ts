export const workflowsPath = "/settings/workflows";
export const usagePath = "/settings/usage";
export const toolsPath = "/settings/tools";
export const workspacesPath = "/settings/workspaces";
export const skillsPath = "/settings/skills";
export const harnessesPath = "/settings/harnesses";
export const providersPath = "/settings/providers";
export const newProviderPath = providersPath + "/new";

export function providerEditPath(id) {
  return providersPath + "/" + encodeURIComponent(id) + "/edit";
}

export function usageRunPath(session, run) {
  return (
    usagePath +
    "/sessions/" +
    encodeURIComponent(session) +
    "/runs/" +
    encodeURIComponent(run)
  );
}

export function harnessPath(id) {
  return "/h/" + encodeURIComponent(id);
}

export function sessionPath(id) {
  return "/sessions/" + encodeURIComponent(id);
}

export function resolvePage(pathname) {
  const path = pathname.replace(/\/+$/, "") || "/";
  if (path === "/") return { kind: "chat" };
  const scoped = /^\/h\/([a-z0-9-]+)(?:\/sessions\/([0-9a-f-]{36}))?$/i.exec(
    path,
  );
  if (scoped) return { kind: "chat", id: scoped[2]?.toLowerCase() };
  const session =
    /^\/sessions\/([0-9a-f]{8}(?:-[0-9a-f]{4}){3}-[0-9a-f]{12})$/i.exec(path);
  if (session) return { kind: "chat", id: session[1].toLowerCase() };
  if (path === "/settings" || path === "/settings.html")
    return { kind: "redirect" };
  if (path === "/usage") return { kind: "redirect", to: usagePath };
  if (path === workflowsPath) return { kind: "workflows" };
  if (path === usagePath) return { kind: "usage" };
  const usageRun =
    /^\/settings\/usage\/sessions\/([a-z0-9-]+)\/runs\/([a-z0-9-]+)$/i.exec(
      path,
    );
  if (usageRun)
    return {
      kind: "usage",
      target: { session: usageRun[1], run: usageRun[2] },
    };
  if (path === toolsPath) return { kind: "tools" };
  if (path === "/settings/appearance") return { kind: "appearance" };
  if (path === workspacesPath) return { kind: "workspaces" };
  if (path === skillsPath) return { kind: "skills" };
  if (path === harnessesPath) return { kind: "harnesses" };
  if (path === providersPath) return { kind: "provider-list" };
  if (path === newProviderPath) return { kind: "provider-new" };
  const edit = /^\/settings\/providers\/([a-zA-Z0-9_-]{1,64})\/edit$/.exec(
    path,
  );
  return edit ? { kind: "provider-edit", id: edit[1] } : { kind: "missing" };
}
