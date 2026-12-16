export class ApiError extends Error {
  constructor(status, problem) {
    super(Object.values(problem?.errors ?? {}).flat()[0] ?? problem?.detail ?? 'Something went wrong. Please try again.');
    this.status = status;
  }
}

export async function api(method, path, body) {
  let response;
  try {
    response = await fetch(`/api${path}`, {
      method,
      headers: body === undefined ? {} : { 'Content-Type': 'application/json' },
      body: body === undefined ? undefined : JSON.stringify(body),
      keepalive: method !== 'GET', // a change made just before the page closes still arrives
    });
  } catch {
    throw new ApiError(0, { detail: 'You appear to be offline.' });
  }
  const text = await response.text();
  let data = null;
  try {
    data = text ? JSON.parse(text) : null;
  } catch { /* a proxy's HTML error page */ }
  if (!response.ok) throw new ApiError(response.status, data);
  return data;
}
