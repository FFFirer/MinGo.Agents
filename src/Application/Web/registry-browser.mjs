import assert from "node:assert/strict";
import { createRequire } from "node:module";
const { chromium } = createRequire(import.meta.url)("playwright");
const browser = await chromium.launch({ channel: "chrome", headless: true });
const page = await browser.newPage();
const errors = [];
let pkg = { id: "pkg", activeDigest: "a", activeVersion: "v1", revision: "r1", enabled: false, versions: [{ name: "tool", version: "v1", digest: "a", files: [{path:"changed.md",digest:"old"},{path:"deleted.md",digest:"old"}] }, { name: "tool", version: "v2", digest: "b", files: [{path:"changed.md",digest:"new"},{path:"added.md",digest:"new"}] }] };
page.on("pageerror", e => errors.push(e.message));
await page.route("**/api/**", async route => {
  const url = new URL(route.request().url());
  let data = [];
  if (url.pathname === "/api/workspaces") data = { enabled: false, items: [] };
  if (url.pathname === "/api/skill-registries") data = [{ id: "skills-sh", name: "skills.sh", capabilities: { search: true, detail: true } }];
  if (url.pathname.endsWith("/search")) data = { items: [{ id: "owner/repo/tool", name: "tool", source: "owner/repo", installs: 2 }], nextCursor: null };
  if (url.pathname.endsWith("/items")) data = { id: "owner/repo/tool", source: "owner/repo", slug: "tool", installs: 2, url: "https://skills.sh/owner/repo/tool" };
  if (url.pathname === "/api/skill-registry-previews") {
    const body = route.request().postDataJSON();
    assert.equal(body.registryId, "github"); assert.equal(body.itemId, "owner/repo");
    data = { previewToken: "token", expiresAt: "2027-01-01", packageId: "p", version: body.revision, digest: "abc", name: "preview tool", description: "fixture", text: "<script>bad()</script>", files: [{ path: "SKILL.md", length: 10, digest: "abc" }], sourceUrl: "https://github.com/owner/repo" };
  }
  if (url.pathname === "/api/skill-packages") { assert.equal(route.request().postDataJSON().previewToken, "token"); data = pkg; }
  if (url.pathname === "/api/skill-packages/pkg") {
    if (route.request().method() === "DELETE") { assert.equal(url.searchParams.get("revision"), "r2"); await route.fulfill({ status: 204 }); return; }
    data = pkg;
  }
  if (url.pathname === "/api/skill-packages/pkg/active") {
    const body = route.request().postDataJSON(); assert.equal(body.version, "v2"); assert.equal(body.expectedRevision, "r1");
    pkg = { ...pkg, activeDigest: "b", activeVersion: "v2", revision: "r2" }; data = pkg;
  }
  await route.fulfill({ json: data });
});
try {
  await page.goto("http://127.0.0.1:5173/settings/skills");
  await page.getByLabel("搜索技能").fill("tool");
  await page.getByRole("button", { name: "搜索", exact: true }).click();
  await page.getByRole("button", { name: "tool", exact: true }).click();
  assert.equal(await page.getByRole("link", { name: "查看来源" }).getAttribute("href"), "https://skills.sh/owner/repo/tool");
  await page.getByLabel("仓库（owner/repo）").fill("owner/repo");
  await page.getByLabel("提交 SHA").fill("a".repeat(40));
  await page.getByRole("button", { name: "预览 GitHub 技能" }).click();
  await page.getByRole("heading", { name: "preview tool" }).waitFor();
  assert.equal(await page.getByLabel("技能正文").textContent(), "<script>bad()</script>");
  assert.equal(await page.getByLabel("技能正文").locator("script").count(), 0);
  await page.getByRole("button", { name: "安装预览版本" }).click();
  await page.getByRole("button", { name: "查看版本" }).click();
  await page.getByText("从 v1（a）切换到 v2（b）").waitFor();
  for (const text of ["新增 1 个文件", "修改 1 个文件", "删除 1 个文件", "added.md", "changed.md", "deleted.md"]) assert.ok(await page.getByText(text, { exact: true }).count());
  page.on("dialog", dialog => dialog.accept());
  await page.getByRole("button", { name: "切换到此版本" }).click();
  await page.getByText(/v2.*当前版本/).waitFor();
  await page.getByRole("button", { name: "卸载技能包" }).click();
  await page.getByRole("button", { name: "卸载技能包" }).waitFor({ state: "hidden" });
  assert.deepEqual(errors, []);
  console.log("Registry search and GitHub preview browser checks passed");
} finally { await browser.close(); }
