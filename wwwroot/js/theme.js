// Runs before the page paints, so the chosen colour scheme never flashes.
(function () {
  var choice = "auto";
  try { choice = localStorage.getItem("acre-theme") || "auto"; } catch (e) { /* storage blocked */ }
  var dark = choice === "dark" || (choice === "auto" && window.matchMedia("(prefers-color-scheme: dark)").matches);
  document.documentElement.setAttribute("data-bs-theme", dark ? "dark" : "light");
  document.documentElement.setAttribute("data-theme-choice", choice);
})();
