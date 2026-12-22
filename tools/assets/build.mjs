// Copies the UI libraries into wwwroot/lib and writes the icon table the IconTagHelper renders inline.
// The output is committed, so neither the app build nor the Docker build needs Node.
import { copyFileSync, mkdirSync, readFileSync, writeFileSync, existsSync } from "node:fs";
import { dirname, join } from "node:path";
import { fileURLToPath } from "node:url";

const here = dirname(fileURLToPath(import.meta.url));
const root = join(here, "..", "..");
const modules = join(here, "node_modules");
const lib = join(root, "wwwroot", "lib");

const files = {
  "tabler/tabler.min.css": "@tabler/core/dist/css/tabler.min.css",
  "tabler/tabler-themes.min.css": "@tabler/core/dist/css/tabler-themes.min.css",
  "tabler/tabler-vendors.min.css": "@tabler/core/dist/css/tabler-vendors.min.css",
  "tabler/tabler.min.js": "@tabler/core/dist/js/tabler.min.js",
  "tom-select/tom-select.complete.min.js": "tom-select/dist/js/tom-select.complete.min.js",
  "tom-select/tom-select.bootstrap5.min.css": "tom-select/dist/css/tom-select.bootstrap5.min.css",
  "tom-select/LICENSE": "tom-select/LICENSE",
  "inter/inter-latin-wght-normal.woff2": "@fontsource-variable/inter/files/inter-latin-wght-normal.woff2",
  "inter/inter-latin-ext-wght-normal.woff2": "@fontsource-variable/inter/files/inter-latin-ext-wght-normal.woff2",
  "inter/LICENSE": "@fontsource-variable/inter/LICENSE",
  "tabler-icons/LICENSE": "@tabler/icons/LICENSE",
};

for (const [target, source] of Object.entries(files)) {
  const to = join(lib, target);
  mkdirSync(dirname(to), { recursive: true });
  copyFileSync(join(modules, source), to);
  // Source maps are not shipped; drop the references so browsers do not ask for them.
  if (/\.(css|js)$/.test(to))
    writeFileSync(to, readFileSync(to, "utf8").replace(/\/[*\/]# sourceMappingURL=\S+( \*\/)?/g, ""));
}

// Only the icons the pages use are shipped. Add a name here and rerun to make it available to <icon name="...">.
const icons = [
  "activity", "adjustments-horizontal", "alert-circle", "alert-triangle", "arrow-left", "arrow-right", "bell", "binary-tree",
  "brand-azure", "building", "calendar", "calendar-event", "check", "chevron-down", "chevron-left", "chevron-right", "chevron-up", "circle-check",
  "circle-dashed", "circle-x", "clipboard-check", "clock", "cloud", "copy", "database", "device-desktop", "external-link",
  "file-text", "filter", "flag", "folder", "folder-plus", "folders", "history", "hourglass", "info-circle", "key", "language",
  "layout-dashboard", "list-check", "lock", "logout", "mail", "mail-cog", "menu-2", "message-circle", "moon", "palette", "pencil",
  "photo", "player-pause", "player-play", "plug-connected", "plus", "refresh", "search", "send", "server", "settings",
  "shield-check", "shield-lock", "sitemap", "sun", "trash", "upload", "user", "user-check", "user-question", "users",
  "users-group", "x", "arrows-sort", "sort-ascending", "sort-descending", "download", "filter-off", "mail-forward",
  "plug-connected-x", "calendar-search", "table-export", "certificate", "file-certificate", "link",
];
const table = {};
for (const name of icons) {
  const path = join(modules, "@tabler/icons/icons/outline", `${name}.svg`);
  if (!existsSync(path)) throw new Error(`Unknown icon: ${name}`);
  const svg = readFileSync(path, "utf8");
  const inner = svg.slice(svg.indexOf(">") + 1, svg.lastIndexOf("</svg>"))
    .replace(/<path stroke="none" d="M0 0h24v24H0z" fill="none"\s*\/>/, "")
    .replace(/\s+/g, " ").trim();
  table[name] = inner;
}
writeFileSync(join(root, "Web", "Resources", "icons.json"), JSON.stringify(table, null, 1) + "\n");
console.log(`Copied ${Object.keys(files).length} files and ${icons.length} icons.`);
