export const el = id => document.getElementById(id);

export async function request(path, method = "GET", body, signal) {
  const response = await fetch("/api" + path, {
    method, signal,
    headers: body === undefined ? {} : { "Content-Type": "application/json" },
    body: body === undefined ? undefined : JSON.stringify(body)
  });
  if (!response.ok) {
    const error = await response.json().catch(() => ({}));
    throw Object.assign(new Error(error.message || error.detail || `请求失败 (${response.status})`), { status: response.status });
  }
  return response;
}

export async function json(...args) {
  return (await request(...args)).json();
}
