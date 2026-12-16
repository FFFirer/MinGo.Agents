export const el = (id: string): any => document.getElementById(id);

export async function request(
  path: string,
  method = "GET",
  body?: unknown,
  signal?: AbortSignal,
) {
  const response = await fetch("/api" + path, {
    method,
    signal,
    headers: body === undefined ? {} : { "Content-Type": "application/json" },
    body: body === undefined ? undefined : JSON.stringify(body),
  });
  if (!response.ok) {
    throw await apiError(response);
  }
  return response;
}

export async function apiError(response: Response) {
  const error: unknown = await response.json().catch(() => null);
  const data = error && typeof error === "object" ? error : {};
  const message = "message" in data && typeof data.message === "string" ? data.message : "";
  const detail = "detail" in data && typeof data.detail === "string" ? data.detail : "";
  return Object.assign(new Error(message || detail || `请求失败 (${response.status})`), {
    status: response.status,
    code: "code" in data && typeof data.code === "string" ? data.code : undefined,
  });
}

export async function json(...args: Parameters<typeof request>) {
  return (await request(...args)).json();
}
