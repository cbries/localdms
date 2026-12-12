// Wird synchron im <head> geladen, damit beim Seitenaufbau kein helles Aufblitzen im Dunkelmodus entsteht.
// Angemeldet gilt die Einstellung aus dem Benutzerprofil (data-theme vom Server); sie wird lokal gespiegelt,
// damit auch die Anmeldeseite im gewohnten Farbschema erscheint.
(function () {
  var root = document.documentElement;
  var theme = root.getAttribute("data-theme") || "system";
  try {
    if (root.getAttribute("data-theme-source") === "server") localStorage.setItem("dms-theme", theme);
    else theme = localStorage.getItem("dms-theme") || theme;
  } catch (e) { /* privater Modus */ }
  var dark = theme === "dark" || (theme === "system" && window.matchMedia && window.matchMedia("(prefers-color-scheme: dark)").matches);
  root.classList.toggle("dark", dark);
  root.setAttribute("data-theme", theme);
})();
