import { useState } from "react";
import { createNight, joinNight, getNight, getToken, forgetMe } from "./lib/api";

// A plain test page. No design yet: its only job is to prove the browser can talk to the API.
export default function App() {
  const [title, setTitle] = useState("Detty December Friday");
  const [alias, setAlias] = useState("Tolu");
  const [code, setCode] = useState("");
  const [result, setResult] = useState(null);
  const [error, setError] = useState("");

  async function run(action) {
    setError("");
    try {
      const data = await action();
      setResult(data);
      if (data?.code) setCode(data.code);
    } catch (e) {
      setResult(null);
      setError(`${e.message}${e.status ? ` (status ${e.status})` : ""}`);
    }
  }

  return (
    <main style={{ maxWidth: 520, margin: "2rem auto", padding: "0 1rem", fontFamily: "system-ui" }}>
      <h1>Motion: connection test</h1>
      <p>
        Saved identity on this device: <b>{getToken() ? "yes" : "none yet"}</b>{" "}
        <button onClick={() => { forgetMe(); setResult(null); }}>Forget me</button>
      </p>

      <h2>1. Create a night</h2>
      <input value={title} onChange={(e) => setTitle(e.target.value)} placeholder="Night title" />{" "}
      <input value={alias} onChange={(e) => setAlias(e.target.value)} placeholder="Your name" />{" "}
      <button onClick={() => run(() => createNight({ title, alias, spot: "Lekki", icon: "⚡" }))}>
        Create
      </button>

      <h2>2. Join with a code</h2>
      <input value={code} onChange={(e) => setCode(e.target.value)} placeholder="Share code" />{" "}
      <button onClick={() => run(() => joinNight(code, alias, "🔥"))}>Join as {alias}</button>

      <h2>3. Read the night</h2>
      <button onClick={() => run(() => getNight(code))} disabled={!code}>
        Load night {code}
      </button>

      {error && <p style={{ color: "crimson" }}>{error}</p>}
      {result && (
        <pre style={{ background: "#f4f4f4", padding: "1rem", overflow: "auto" }}>
          {JSON.stringify(result, null, 2)}
        </pre>
      )}
    </main>
  );
}