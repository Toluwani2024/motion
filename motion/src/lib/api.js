// All talking to the Motion API happens here, so screens never build requests by hand.

const API = import.meta.env.VITE_API_URL ?? "http://localhost:5275";
const KEY = "motion.session";

// The phone's identity: one token, kept on the device. Wrapped in try/catch because
// storage can be blocked (private mode) and must never crash the app.
export function getToken() {
  try {
    return localStorage.getItem(KEY) || null;
  } catch {
    return null;
  }
}

function saveToken(token) {
  try {
    localStorage.setItem(KEY, token);
  } catch {
    /* the app still works for this session, it just will not be remembered */
  }
}

export function forgetMe() {
  try {
    localStorage.removeItem(KEY);
  } catch {
    /* nothing to do */
  }
}

// One place that sends requests. Adds the token when we have one, and turns
// errors into a plain Error with a readable message and the HTTP status.
async function request(method, path, body) {
  const headers = {};
  if (body !== undefined) headers["Content-Type"] = "application/json";
  const token = getToken();
  if (token) headers["Authorization"] = `Bearer ${token}`;

  let res;
  try {
    res = await fetch(`${API}${path}`, {
      method,
      headers,
      body: body === undefined ? undefined : JSON.stringify(body),
    });
  } catch {
    const e = new Error("Cannot reach Motion. Check your connection and try again.");
    e.status = 0;
    throw e;
  }

  let data = null;
  try {
    data = await res.json();
  } catch {
    /* some replies have no body */
  }

  if (!res.ok) {
    const e = new Error(data?.error ?? `Something went wrong (${res.status}).`);
    e.status = res.status;
    throw e;
  }
  return data;
}

// Creating or joining returns a token. We keep it, so this phone is the same person next time.
function remember(data) {
  if (data?.token) saveToken(data.token);
  return data;
}

const enc = encodeURIComponent;

// ---- nights ----
export const createNight = (fields) => request("POST", "/api/nights", fields).then(remember);
export const joinNight = (code, alias, icon) =>
  request("POST", `/api/nights/${enc(code)}/join`, { alias, icon }).then(remember);
export const getNight = (code) => request("GET", `/api/nights/${enc(code)}`);

// ---- status and feed ----
export const setStatus = (code, status) =>
  request("PUT", `/api/nights/${enc(code)}/status`, { status });
export const getEvents = (code, afterId = 0) =>
  request("GET", `/api/nights/${enc(code)}/events?afterId=${afterId}`);

// ---- voting ----
export const getPoll = (code) => request("GET", `/api/nights/${enc(code)}/poll`);
export const proposeSpot = (code, name, area, note) =>
  request("POST", `/api/nights/${enc(code)}/proposals`, { name, area, note });
export const castVote = (code, proposalId) =>
  request("POST", `/api/nights/${enc(code)}/votes`, { proposalId });
export const closePoll = (code) => request("POST", `/api/nights/${enc(code)}/poll/close`);

// ---- safety ----
export const getSafety = (code) => request("GET", `/api/nights/${enc(code)}/safety`);
export const endNight = (code) => request("POST", `/api/nights/${enc(code)}/end`);

// ---- location (opt-in, expires) ----
export const shareLocation = (code, lat, lng, accuracyM) =>
  request("PUT", `/api/nights/${enc(code)}/location`, { lat, lng, accuracyM });
export const stopLocation = (code) => request("DELETE", `/api/nights/${enc(code)}/location`);
export const getLocations = (code) => request("GET", `/api/nights/${enc(code)}/locations`);