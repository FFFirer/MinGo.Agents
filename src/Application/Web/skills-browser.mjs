import assert from "node:assert/strict";
import { mkdir, readFile, writeFile } from "node:fs/promises";
import { createRequire } from "node:module";
import { join } from "node:path";

const { chromium } = createRequire(import.meta.url)("playwright");
const [base, artifacts, fixture] = process.argv.slice(2);
assert(base && artifacts && fixture, "Usage: node skills-browser.mjs <hold-url> <artifact-directory> <hold-folder>");
await mkdir(artifacts, { recursive: true });
const browser = await chromium.launch({ channel: "chrome" });
const page = await browser.newPage({ viewport: { width: 1258, height: 622 } });
page.setDefaultTimeout(10_000);
const errors = [];
page.on("pageerror", (error) => errors.push(error.message));
const request = async (path, options) => {
  const response = await page.request.fetch(base + "/api" + path, options);
  assert(response.ok(), `${path}: ${response.status()} ${await response.text()}`);
  return response.status() === 204 ? null : response.json();
};
const goto = (path) => page.goto(base + path);
const button = (name) => page.getByRole("button", { name, exact: true });
const addAttachment = async () => {
  await button("添加附件").click();
  const [chooser] = await Promise.all([page.waitForEvent("filechooser"), button("文件或图片").click()]);
  await chooser.setFiles({ name: "fixture.txt", mimeType: "text/plain", buffer: Buffer.from("A short attachment") });
  await button("移除附件 fixture.txt").waitFor();
};
const choose = async (group, name) => {
  await page.getByRole("button", { name: /^技能：/ }).click();
  const option = page.locator("#skill-picker-panel").getByRole("group", { name: group, exact: true })
    .getByRole("button", { name: new RegExp(name) });
  await option.click();
};
const skillFile = (name) => `---\nname: ${name}\ndescription: Format meeting decisions for the browser test.\ncompatibility: Browser test only\n---\n\nMeeting decisions.\n\n<script>window.skillScriptExecuted = true</script>\n`;
const importedName = "browser-meeting-notes-" + Date.now();
const setState = (path, item, enabled) => request(`${path}/${encodeURIComponent(item.id)}/state`, {
  method: "PUT", data: { enabled, digest: item.digest },
});

try {
  const sessions = await request("/sessions");
  const details = await Promise.all(sessions.map((session) => request("/sessions/" + session.id)));
  const pure = details.find((session) => !session.workspaceId && !session.plan.toolNames.length);
  const projectA = details.find((session) => session.title === "项目代码评审");
  const projectB = details.find((session) => session.title === "另一个项目");
  assert(pure && projectA?.workspaceId && projectB?.workspaceId, "Expected a zero-tool session and two project sessions");
  const projectPath = (session) => `/workspaces/${session.workspaceId}/skills`;
  const projectSkills = await request(projectPath(projectA));
  const project = projectSkills.find((item) => item.status === "enabled") ??
    projectSkills.find((item) => item.canEnable);
  assert(project, "Fixture must contain a valid project skill");
  if (project.status !== "enabled") await setState(projectPath(projectA), project, true);
  const missing = await request(`/sessions/${projectB.id}/skills`);
  assert(!missing.some((item) => item.id === project.id));
  const repeatedName = (await request(projectPath(projectB))).find((item) => item.name === project.name);
  assert(repeatedName && repeatedName.id !== project.id);

  // Exercise the production route and both network and validation recovery.
  await page.route("**/api/skills", (route) => route.request().method() === "GET"
    ? route.fulfill({ status: 500, json: { message: "Temporary catalog error" } })
    : route.continue(), { times: 1 });
  const load = await goto("/settings/skills");
  assert.equal(load.status(), 200);
  await page.getByRole("heading", { name: "技能", exact: true }).waitFor();
  await page.getByRole("alert").filter({ hasText: "Temporary catalog error" }).waitFor();
  await button("重试读取清单").click();
  await page.getByRole("alert").filter({ hasText: "Temporary catalog error" }).waitFor({ state: "hidden" });
  await page.reload();
  await page.getByRole("heading", { name: "技能", exact: true }).waitFor();
  const file = page.getByLabel("导入 SKILL.md");
  await file.setInputFiles({ name: "SKILL.md", mimeType: "text/markdown", buffer: Buffer.from("invalid") });
  await button("导入技能").click();
  await page.getByRole("alert").filter({ hasText: "技能文件格式无效" }).waitFor();

  // Use the browser file chooser and keyboard to submit and enable the preview.
  await file.focus();
  const [chooser] = await Promise.all([page.waitForEvent("filechooser"), page.keyboard.press("Space")]);
  await chooser.setFiles({ name: "SKILL.md", mimeType: "text/markdown", buffer: Buffer.from(skillFile(importedName)) });
  await page.keyboard.press("Tab");
  assert.equal(await page.locator(":focus").textContent(), "导入技能");
  await page.keyboard.press("Enter");
  const preview = page.getByRole("dialog", { name: importedName });
  await preview.waitFor();
  assert.equal(await preview.locator("script").count(), 0);
  assert.equal(await page.evaluate(() => window.skillScriptExecuted), undefined);
  assert.match(await preview.getByLabel("技能正文").textContent(), /<script>/);
  await page.screenshot({ path: join(artifacts, "desktop-skill-preview.png") });
  await preview.getByRole("button", { name: "启用此版本", exact: true }).focus();
  await page.keyboard.press("Enter");
  await preview.getByRole("status").filter({ hasText: "技能已启用" }).waitFor();
  await page.keyboard.press("Escape");
  await preview.waitFor({ state: "hidden" });
  assert.equal(await page.locator(":focus").getAttribute("id"), "skill-file");
  const application = (await request("/skills")).find((item) => item.name === importedName);
  assert.equal(application?.status, "enabled");
  await page.getByRole("combobox", { name: /^技能库/ }).selectOption(projectA.workspaceId);
  await button("预览 " + project.name).click();
  const projectPreview = page.getByRole("dialog", { name: project.name });
  await projectPreview.getByText("项目 · 已启用").waitFor();
  await projectPreview.getByLabel("技能正文").filter({ hasText: "PROJECT-A-PRIVATE" }).waitFor();
  assert.equal(await projectPreview.getByRole("button", { name: "移除技能" }).count(), 0);
  await button("关闭预览").click();

  await goto("/sessions/" + pure.id);
  const skillButton = () => page.getByRole("button", { name: /^技能：/ });
  await skillButton().press("Enter");
  const search = page.getByRole("searchbox", { name: "搜索技能" });
  await search.fill("Format meeting decisions");
  await page.locator("#skill-picker-panel").getByRole("button", { name: new RegExp(importedName) }).waitFor();
  await search.fill(importedName);
  await page.locator("#skill-picker-panel").getByRole("button", { name: new RegExp(importedName) }).waitFor();
  await page.keyboard.press("ArrowDown");
  await page.keyboard.press("Enter");
  assert.match(await skillButton().getAttribute("aria-label"), new RegExp(importedName));

  const send = async (prompt, expectedStatus, clickCount = 1) => {
    await page.getByRole("textbox", { name: "消息" }).fill(prompt);
    const result = page.waitForResponse((response) => response.request().method() === "POST" && response.url().endsWith("/turns"));
    await button("发送").click({ clickCount });
    const response = await result;
    assert.equal(response.status(), expectedStatus);
    return response.request().postDataJSON();
  };
  const appSelection = { id: application.id, digest: application.digest };

  // Flip state after selection so the actual POST exercises the stale selection.
  await addAttachment();
  await setState("/skills", application, false);
  const rejected = await send("Preserve this draft", 404);
  assert.deepEqual(rejected.skill, appSelection);
  assert.equal(rejected.attachmentIds.length, 1);
  await page.getByRole("alert").filter({ hasText: /无法使用此技能/ }).waitFor();
  assert.equal(await page.getByRole("textbox", { name: "消息" }).inputValue(), "Preserve this draft");
  await button("移除本轮技能").waitFor();
  await button("移除附件 fixture.txt").click();
  await setState("/skills", application, true);
  await choose("应用库", importedName);

  // A lost first SSE connection must replay the same execution without a second POST.
  let failedReads = 0;
  await page.route("**/executions/*/events?*", (route) => {
    failedReads++;
    return route.abort("connectionreset");
  }, { times: 1 });
  let submits = 0;
  page.on("request", (out) => {
    if (out.method() === "POST" && out.url().endsWith("/turns")) submits++;
  });
  assert.deepEqual((await send("Summarize the meeting", 202, 2)).skill, appSelection);
  const loaded = (digest) => page.locator(".message-skill").filter({ hasText: "手动加载技能" })
    .filter({ has: page.locator("code", { hasText: digest.slice(0, 8) }) });
  await loaded(application.digest).waitFor();
  assert.equal(failedReads, 1);
  assert.equal(submits, 1);
  await button("移除本轮技能").waitFor({ state: "hidden" });
  const followup = await send("No skill in this follow-up", 202);
  assert.equal(followup.skill, undefined);
  await page.getByRole("button", { name: "发送", exact: true }).waitFor();
  await page.reload();
  await loaded(application.digest).waitFor();

  await choose("应用库", importedName);
  await addAttachment();
  const failed = await send("FAIL-ONCE", 202);
  assert.deepEqual(failed.skill, appSelection);
  assert.equal(failed.attachmentIds.length, 1);
  await button("重试技能轮次").waitFor();
  const retry = page.waitForResponse((response) => response.request().method() === "POST" && response.url().endsWith("/turns"));
  await button("重试技能轮次").click();
  const retryResponse = await retry;
  assert.equal(retryResponse.status(), 202);
  const retryBody = retryResponse.request().postDataJSON();
  assert.deepEqual(retryBody.skill, appSelection);
  assert.deepEqual(retryBody.attachmentIds, failed.attachmentIds);
  await loaded(application.digest).last().waitFor();
  await page.locator(".message-markdown").getByText("workspace-ok", { exact: true }).last().waitFor();
  await page.waitForFunction(() => !document.querySelector("#send").disabled);
  const beforeBlockedRetry = submits;
  await setState("/skills", application, false);
  await button("重试技能轮次").click();
  await page.getByRole("alert").filter({ hasText: "原技能版本已不可用" }).waitFor();
  assert.equal(submits, beforeBlockedRetry);
  assert.equal(await page.getByRole("textbox", { name: "消息" }).inputValue(), "FAIL-ONCE");
  await button("移除本轮技能").click();
  await button("移除附件 fixture.txt").click();
  await page.getByRole("textbox", { name: "消息" }).fill("");
  await setState("/skills", application, true);
  await page.reload();
  await button("重试技能轮次").click();
  await page.getByRole("alert").filter({ hasText: "请重新上传原附件 fixture.txt 后发送" }).waitFor();
  assert.equal(submits, beforeBlockedRetry);
  assert.equal(await page.getByRole("textbox", { name: "消息" }).inputValue(), "FAIL-ONCE");
  assert.equal(await button("移除附件 fixture.txt").count(), 0);

  const clickSession = (session) => page.locator(`#sessions a[data-id="${session.id}"]`).click();
  await clickSession(projectA);
  await choose("项目", project.name);
  let releaseLateResponse;
  const lateResponse = new Promise((resolve) => { releaseLateResponse = resolve; });
  let lateRouteFinished;
  const lateRoute = new Promise((resolve) => { lateRouteFinished = resolve; });
  await page.route(`**/api/sessions/${projectA.id}/skills`, async (route) => {
    try {
      const response = await route.fetch();
      await lateResponse;
      await route.fulfill({ response });
    } catch {
      // Chromium can cancel the session's original request during navigation.
    } finally {
      lateRouteFinished();
    }
  }, { times: 1 });
  const lateRequest = page.waitForRequest(`**/api/sessions/${projectA.id}/skills`);
  await skillButton().click();
  await lateRequest;
  await clickSession(projectB);
  await skillButton().click();
  await page.locator("#skill-picker-panel").getByRole("group", { name: "应用库", exact: true }).waitFor();
  assert.equal(await button("移除本轮技能").count(), 0);
  const ownProject = (await request(`/sessions/${projectB.id}/skills`)).find((item) => item.source === "project");
  if (ownProject) assert.notEqual(ownProject.id, project.id);
  releaseLateResponse();
  await lateRoute;
  assert.equal(await page.locator("#skill-picker-panel").getByText(project.digest.slice(0, 8), { exact: false }).count(), 0);
  await clickSession(projectA);
  await button("移除本轮技能").waitFor();
  assert.deepEqual((await send("Review the project sample", 202)).skill, { id: project.id, digest: project.digest });
  await loaded(project.digest).last().waitFor();
  await page.waitForFunction(() => !document.querySelector("#send").disabled);

  // Repeat the real browser interaction at the mobile breakpoint in dark mode.
  await page.setViewportSize({ width: 390, height: 844 });
  await page.emulateMedia({ colorScheme: "dark" });
  await page.waitForFunction(() => document.documentElement.dataset.theme === "dark");
  await skillButton().click();
  await page.getByRole("searchbox", { name: "搜索技能" }).waitFor();
  await page.getByRole("status").filter({ hasText: "正在读取会话技能" }).waitFor({ state: "hidden" });
  await page.screenshot({ path: join(artifacts, "mobile-skill-picker.png") });
  await page.keyboard.press("Escape");
  assert.match(await page.locator(":focus").getAttribute("aria-label"), /^技能：/);
  await addAttachment();
  await button("移除附件 fixture.txt").click();
  const beforeRefresh = submits;
  await send("BLOCK", 202);
  await page.reload();
  await button("停止").click();
  await page.getByRole("status").filter({ hasText: "已停止生成" }).waitFor();
  assert.equal(submits, beforeRefresh + 1);

  await goto("/settings/skills");
  await button("预览 " + importedName).click();
  await page.getByRole("dialog", { name: application.name }).waitFor();
  assert.equal(await page.evaluate(() => document.documentElement.scrollWidth <= innerWidth), true);
  await page.screenshot({ path: join(artifacts, "mobile-skill-preview.png") });
  const appFile = join(fixture, "data", "skills", importedName, "SKILL.md");
  assert.equal(await readFile(appFile, "utf8"), skillFile(importedName));
  const updatedFile = skillFile(importedName).replace("compatibility:", "metadata:\n  mingo-requires-workspace: 'true'\ncompatibility:");
  await writeFile(appFile, updatedFile + "\nChanged while preview was open.\n");
  const conflict = page.waitForResponse((response) => response.request().method() === "PUT" &&
    response.url().includes("/api/skills/"));
  await button("禁用技能").click();
  assert.equal((await conflict).status(), 409);
  await page.getByRole("alert").filter({ hasText: "请重新读取预览" }).waitFor();
  assert.equal(await button("启用此版本").count(), 0);
  await button("重新读取预览").click();
  await preview.getByLabel("技能正文").filter({ hasText: "Changed while preview was open." }).waitFor();
  await button("启用此版本").click();
  await preview.getByRole("status").filter({ hasText: "技能已启用" }).waitFor();
  await goto("/sessions/" + pure.id);
  await skillButton().click();
  await page.getByRole("searchbox", { name: "搜索技能" }).fill(importedName);
  const unavailable = page.locator("#skill-picker-panel").getByRole("button", { name: /需要绑定工作区/ });
  await unavailable.waitFor();
  assert.equal(await unavailable.getAttribute("aria-disabled"), "true");
  await page.keyboard.press("Enter");
  assert.equal(await button("移除本轮技能").count(), 0);
  await goto("/settings/skills");
  await button("预览 " + importedName).click();
  await button("移除技能").click();
  const confirmation = page.getByRole("dialog", { name: new RegExp(`移除 ${application.name}`) });
  await confirmation.waitFor();
  await page.keyboard.press("Escape");
  await confirmation.waitFor({ state: "hidden" });
  await button("移除技能").click();
  await confirmation.getByRole("button", { name: "移除技能", exact: true }).click();
  await page.getByRole("status").filter({ hasText: "技能已移除" }).waitFor();
  await goto("/sessions/" + pure.id);
  await loaded(application.digest).first().waitFor();
  await button("打开侧边栏").click();
  await button("新会话").click();
  await button("纯对话").click();
  await page.getByRole("textbox", { name: "消息" }).fill("First turn draft");
  await button("创建会话并选用技能").click();
  await page.getByRole("searchbox", { name: "搜索技能" }).waitFor();
  assert.equal(await page.getByRole("textbox", { name: "消息" }).inputValue(), "First turn draft");
  assert.deepEqual(errors, []);
  console.log("Skills browser: management, pure chat, project isolation, reconnect, keyboard and mobile passed.");
} catch (error) {
  await page.screenshot({ path: join(artifacts, "failure.png") });
  await writeFile(join(artifacts, "failure.txt"), await page.evaluate(() =>
    [location.href, document.activeElement?.getAttribute("aria-label"), document.body.innerText].join("\n")));
  throw error;
} finally {
  await writeFile(join(artifacts, "page-errors.json"), JSON.stringify(errors));
  await browser.close();
}
