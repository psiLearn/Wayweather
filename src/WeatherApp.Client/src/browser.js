export function suggestedLocalDateTime() {
  const date = new Date(Date.now() + 2 * 60 * 60 * 1000);
  date.setMinutes(0, 0, 0);
  const pad = (value) => String(value).padStart(2, "0");
  return date.getFullYear() + "-" + pad(date.getMonth() + 1) + "-" + pad(date.getDate())
    + "T" + pad(date.getHours()) + ":" + pad(date.getMinutes());
}

export function localUtcOffsetMinutes(localDateTime) {
  return -new Date(localDateTime).getTimezoneOffset();
}

export function timeZoneName() {
  return Intl.DateTimeFormat().resolvedOptions().timeZone || "Local time";
}

export function initializeTheme() {
  const stored = localStorage.getItem("wayweather-theme");
  const theme = stored === "light" || stored === "dark"
    ? stored
    : (window.matchMedia("(prefers-color-scheme: dark)").matches ? "dark" : "light");
  document.documentElement.dataset.theme = theme;
  return theme;
}

export function setTheme(theme) {
  document.documentElement.dataset.theme = theme;
  localStorage.setItem("wayweather-theme", theme);
}

export function apiBaseUrl() {
  const configured = window.WEATHER_API_BASE;
  if (typeof configured === "string" && configured.trim()) return configured.trim();
  return window.location.port === "5173" ? "http://localhost:5080" : "";
}
