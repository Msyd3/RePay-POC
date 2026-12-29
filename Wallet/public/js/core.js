"use strict";
window.RePay = (() => {
  const digits = value => String(value ?? "").replace(/[٠-٩۰-۹]/g, d => String(d.charCodeAt(0) - (d >= "۰" ? 0x06F0 : 0x0660)));
  const phone = value => digits(value).replace(/\D/g, "").slice(0, 10);
  const validPhone = value => /^05\d{8}$/.test(value);
  const money = (minor, decimals = 2) => {
    if (!Number.isSafeInteger(minor) || minor < 0) throw new Error("Invalid amount");
    return new Intl.NumberFormat("en-SA", { minimumFractionDigits: decimals, maximumFractionDigits: 2 }).format(minor / 100);
  };
  const safeId = value => {
    if (typeof value !== "string" || !/^[a-zA-Z0-9_-]{1,160}$/.test(value)) throw new Error("Invalid ID");
    return value;
  };
  const validateReceipt = (data, id) => {
    if (!data || data.id !== id || data.currency !== "SAR" || !Number.isSafeInteger(data.amountMinor) || data.amountMinor <= 0 || !["pending", "paid", "failed", "cancelled"].includes(data.status)) throw new Error("Invalid receipt");
    return data;
  };
  // GitHub Pages is a static origin. The pilot uses short-lived, server-issued
  // opaque credentials in memory only, not cross-site cookies or browser storage.
  const split = location.origin === "https://wallet.repay.sa";
  const splitOrigin = "https://repay-whatsapp-gateway-xtnyng.tarout.app";
  const tokenPattern = /^[0-9a-f]{64}$/;
  const splitRoutes = /^\/api\/(?:session|profile|auth\/(?:logout|register|otp\/(?:request|resend|verify))|wallet\/(?:test-cards(?:\/remove)?|transfer-reviews\/[0-9a-f]{32}(?:\/acknowledge)?|vault\/(?:status|cards(?:\/[a-f0-9]{32})?|agent-grant)|approvals\/[a-f0-9]{32}(?:\/decision|\/challenge|\/bank-challenge)?))$/;
  let access = null, csrf = null, bootstrap = null, verified = false, deadline = 0, sessionTimer = null;
  const reset = () => { if(sessionTimer!==null)window.clearTimeout?.(sessionTimer);sessionTimer=null;access=null;csrf=null;bootstrap=null;verified=false;deadline=0; };
  const expire = () => { reset();window.dispatchEvent?.(new Event("repay-session-expired")); };
  const checkExpiry = () => { if(verified && Date.now()>=deadline)expire(); };
  if(split){window.addEventListener?.("focus",checkExpiry);window.addEventListener?.("pageshow",checkExpiry);}

  async function splitRequest(path, method, data) {
    if (!splitRoutes.test(path)) throw Error("Unsupported wallet API route");
    const url = new URL(path, splitOrigin);
    const headers = { Accept: "application/json" };
    if (access) headers.Authorization = "Bearer " + access;
    if (method !== "GET") {
      if (!access || !csrf) throw Error("Missing session");
      headers["X-CSRF-Token"] = csrf;
      headers["Content-Type"] = "application/json";
    }
    const response = await fetch(url, { method, headers, credentials: "omit", mode: "cors",
      redirect: "error", cache: "no-store", ...(data ? { body: JSON.stringify(data) } : {}), signal: AbortSignal.timeout(15000) });
    if (!response.ok) {
      if (verified && response.status === 401 && path !== "/api/auth/otp/verify") {
        expire();
      }
      const error = new Error("API request failed"); error.status = response.status; throw error;
    }
    const result = response.status === 204 ? {} : await response.json();
    if (path === "/api/session") {
      if (!tokenPattern.test(result.csrfToken || "")) throw Error("Invalid CSRF");
      if (!access) {
        if (!tokenPattern.test(result.sessionToken || "")) throw Error("Invalid session");
        access = result.sessionToken;
      } else if (result.sessionToken) throw Error("Unexpected session");
      csrf = result.csrfToken;
      return { csrfToken: csrf };
    }
    if (path === "/api/auth/otp/verify") {
      if (result.status !== "verified" || !tokenPattern.test(result.sessionToken || "")) throw Error("Invalid verification response");
      access = result.sessionToken; csrf = null; verified = true;deadline=Date.now()+15*60*1000;sessionTimer=window.setTimeout?.(expire,15*60*1000)??null;
      return { status: "verified" };
    }
    if (path === "/api/auth/logout") reset();
    return result;
  }
  async function splitSession() {
    if (access && csrf) return { csrfToken: csrf };
    if (!bootstrap) bootstrap = splitRequest("/api/session", "GET").finally(() => { bootstrap = null; });
    return bootstrap;
  }
  async function api(path, { method = "GET", data } = {}) {
    if (split) {
      checkExpiry();
      if (typeof path !== "string" || !splitRoutes.test(path)) throw Error("Invalid wallet API destination");
      if (path === "/api/session") {
        if (method !== "GET") throw Error("Invalid session method");
        return splitSession();
      }
      await splitSession();
      return splitRequest(path, method, data);
    }
    const url = new URL(path, location.origin);
    if (url.origin !== location.origin || !url.pathname.startsWith("/api/")) throw new Error("Invalid API destination");
    const headers = { Accept: "application/json" };
    if (method !== "GET") {
      const session = await api("/api/session");
      if (typeof session.csrfToken !== "string" || !session.csrfToken) throw new Error("Missing CSRF token");
      headers["X-CSRF-Token"] = session.csrfToken;
      if (!(data instanceof FormData)) headers["Content-Type"] = "application/json";
    }
    const response = await fetch(url, { method, credentials: "same-origin", cache: "no-store", headers, ...(data ? { body: data instanceof FormData ? data : JSON.stringify(data) } : {}), signal: AbortSignal.timeout(15000) });
    if (!response.ok) { const error = new Error("API request failed"); error.status = response.status; throw error; }
    if (response.status === 204) return {};
    return response.json();
  }
  function clearChallenge() { for (const key of ["repay-otp-challenge", "repay-otp-deadline", "repay-otp-demo"]) sessionStorage.removeItem(key); }
  return { digits, phone, validPhone, money, safeId, validateReceipt, api, clearChallenge };
})();
