// Progressive enhancements. Every page works without this file.
(function () {
  "use strict";
  var root = document.documentElement;

  // Theme: light, dark or follow the system.
  function applyTheme(choice) {
    var dark = choice === "dark" || (choice === "auto" && window.matchMedia("(prefers-color-scheme: dark)").matches);
    root.setAttribute("data-bs-theme", dark ? "dark" : "light");
    root.setAttribute("data-theme-choice", choice);
    document.querySelectorAll("[data-theme-set]").forEach(function (button) {
      button.classList.toggle("active", button.getAttribute("data-theme-set") === choice);
    });
  }
  function currentTheme() {
    try { return localStorage.getItem("acre-theme") || "auto"; } catch (e) { return "auto"; }
  }
  document.querySelectorAll("[data-theme-set]").forEach(function (button) {
    button.addEventListener("click", function () {
      var choice = button.getAttribute("data-theme-set");
      try { localStorage.setItem("acre-theme", choice); } catch (e) { /* storage blocked */ }
      applyTheme(choice);
    });
  });
  window.matchMedia("(prefers-color-scheme: dark)").addEventListener("change", function () {
    if (currentTheme() === "auto") applyTheme("auto");
  });
  applyTheme(currentTheme());

  // Preselect the browser's time zone where the server could not know it.
  document.querySelectorAll("select[data-detect-zone]").forEach(function (select) {
    try {
      var zone = Intl.DateTimeFormat().resolvedOptions().timeZone;
      if (zone && select.querySelector('option[value="' + CSS.escape(zone) + '"]')) select.value = zone;
    } catch (e) { /* keep the server default */ }
  });

  // Searchable selects.
  if (window.TomSelect) {
    document.querySelectorAll("select[data-searchable]").forEach(function (select) {
      new TomSelect(select, {
        maxOptions: null,
        allowEmptyOption: true,
        searchField: ["text", "optgroup"],
        copyClassesToDropdown: false,
        // Inside a dialog the list stays in the dialog, so it shows above the backdrop and keeps focus there.
        dropdownParent: select.closest(".modal") ? null : "body",
        render: { no_results: function () { return '<div class="no-results">' + (select.getAttribute("data-empty") || "") + "</div>"; } }
      });
    });
    document.querySelectorAll("select[data-people]").forEach(function (select) {
      var url = select.getAttribute("data-people");
      new TomSelect(select, {
        valueField: "value",
        labelField: "text",
        searchField: ["text"],
        allowEmptyOption: true,
        preload: "focus",
        // Inside a dialog the list stays in the dialog, so it shows above the backdrop and keeps focus there.
        dropdownParent: select.closest(".modal") ? null : "body",
        load: function (query, done) {
          fetch(url + "?q=" + encodeURIComponent(query), { credentials: "same-origin", headers: { Accept: "application/json" } })
            .then(function (response) { return response.ok ? response.json() : []; })
            .then(done, function () { done(); });
        },
        render: { no_results: function () { return '<div class="no-results">' + (select.getAttribute("data-empty") || "") + "</div>"; } }
      });
    });
  }

  // Folder tree: a dialog that creates a folder under the node whose "+" was used, preselecting the owner it would inherit.
  var createModal = document.getElementById("create-folder");
  var Modal = window.tabler && (window.tabler.Modal || (window.tabler.bootstrap && window.tabler.bootstrap.Modal));
  if (createModal) {
    createModal.addEventListener("show.bs.modal", function (event) {
      var trigger = event.relatedTarget;
      if (!trigger || !trigger.hasAttribute("data-parent-id")) return;
      createModal.querySelector("[data-create-parent]").value = trigger.getAttribute("data-parent-id") || "";
      createModal.querySelector("[data-create-path]").textContent = trigger.getAttribute("data-parent-path") || "";
      var select = createModal.querySelector("select[name=ownerId]");
      var owner = trigger.getAttribute("data-owner-id");
      if (select && select.tomselect) {
        if (owner) {
          select.tomselect.addOption({ value: owner, text: trigger.getAttribute("data-owner-label") || owner });
          select.tomselect.setValue(owner, true);
        } else {
          select.tomselect.clear(true);
        }
      }
    });
    createModal.addEventListener("shown.bs.modal", function () {
      var name = document.getElementById("create-name");
      if (name) name.focus();
    });
    // Rendered open by the server (a link without script, or a failed attempt): hand it to the dialog script.
    if (createModal.getAttribute("data-open") === "true" && Modal) {
      createModal.classList.remove("d-block");
      createModal.classList.add("fade");
      document.querySelectorAll("[data-static-backdrop]").forEach(function (backdrop) { backdrop.remove(); });
      Modal.getOrCreateInstance(createModal).show();
    }
  }

  // Folder tree: drag a folder onto another folder or the root to move it there, after a confirmation.
  var tree = document.querySelector("[data-folder-tree]");
  var moveForm = document.getElementById("move-folder");
  if (tree && moveForm) {
    var dragged = null;
    var clearTargets = function () {
      tree.querySelectorAll(".drop-target").forEach(function (link) { link.classList.remove("drop-target"); });
    };
    var linkOf = function (node) { return node && node.closest ? node.closest("a.folder-link") : null; };
    // Not into itself or its own subtree, and not where it already is.
    var targetOf = function (event) {
      var link = linkOf(event.target);
      if (!link || !dragged || link === dragged) return null;
      var item = dragged.closest("li");
      if (!item || item.contains(link)) return null;
      var parentItem = item.parentElement.closest("li");
      var parentId = parentItem ? parentItem.querySelector("a.folder-link").getAttribute("data-folder-id") : "";
      return link.getAttribute("data-folder-id") === parentId ? null : link;
    };
    tree.addEventListener("dragstart", function (event) {
      var link = linkOf(event.target);
      if (!link || link.getAttribute("draggable") !== "true") return;
      dragged = link;
      event.dataTransfer.effectAllowed = "move";
      event.dataTransfer.setData("text/plain", link.getAttribute("data-folder-path") || "");
      link.classList.add("dragging");
    });
    tree.addEventListener("dragend", function () {
      if (dragged) dragged.classList.remove("dragging");
      dragged = null;
      clearTargets();
    });
    tree.addEventListener("dragover", function (event) {
      var link = targetOf(event);
      if (!link) return;
      event.preventDefault();
      event.dataTransfer.dropEffect = "move";
      if (!link.classList.contains("drop-target")) {
        clearTargets();
        link.classList.add("drop-target");
      }
    });
    tree.addEventListener("dragleave", function (event) {
      var link = linkOf(event.target);
      if (link && !link.contains(event.relatedTarget)) link.classList.remove("drop-target");
    });
    tree.addEventListener("drop", function (event) {
      var link = targetOf(event);
      if (!link) return;
      event.preventDefault();
      var source = dragged;
      clearTargets();
      var message = (tree.getAttribute("data-move-confirm") || "")
        .replace("{0}", source.getAttribute("data-folder-path")).replace("{1}", link.getAttribute("data-folder-path"));
      if (!window.confirm(message)) return;
      moveForm.elements.moveId.value = source.getAttribute("data-folder-id");
      moveForm.elements.parentId.value = link.getAttribute("data-folder-id");
      moveForm.submit();
    });
  }

  // New directory source and mail settings: show only the settings of the chosen type.
  var kinds = document.querySelectorAll('input[type=radio][name="Input.Kind"], input[type=radio][data-kind-choice]');
  if (kinds.length) {
    var showKind = function () {
      var chosen = Array.prototype.find.call(kinds, function (radio) { return radio.checked; });
      document.querySelectorAll("[data-kind]").forEach(function (fieldset) {
        fieldset.hidden = !!chosen && fieldset.getAttribute("data-kind") !== chosen.value;
        // Types share field names (client ID, account), so only the chosen type's fields may be sent.
        if (fieldset.tagName === "FIELDSET") fieldset.disabled = fieldset.hidden;
      });
      document.querySelectorAll("[data-example-true]").forEach(function (field) {
        if (chosen) field.placeholder = field.getAttribute("data-example-" + chosen.value) || "";
      });
    };
    kinds.forEach(function (radio) { radio.addEventListener("change", showKind); });
    showKind();
  }

  // Ask before destructive or far-reaching actions.
  // A button's own data-confirm wins over its form's, so one form can carry several actions.
  document.addEventListener("submit", function (event) {
    var button = event.submitter;
    var source = button && button.hasAttribute("data-confirm") ? button
      : event.target.hasAttribute("data-confirm") ? event.target : null;
    if (source && !window.confirm(source.getAttribute("data-confirm"))) event.preventDefault();
  });

  // Row selection: a header box that selects every enabled row, and a live count of the selected rows.
  document.querySelectorAll("[data-check-all]").forEach(function (all) {
    var name = all.getAttribute("data-check-all");
    var boxes = function () { return document.querySelectorAll('input[type=checkbox][name="' + name + '"]:not(:disabled)'); };
    var counters = document.querySelectorAll('[data-check-count="' + name + '"]');
    var update = function () {
      var list = boxes(), checked = 0;
      list.forEach(function (box) { if (box.checked) checked++; });
      all.checked = list.length > 0 && checked === list.length;
      all.indeterminate = checked > 0 && checked < list.length;
      counters.forEach(function (counter) {
        counter.textContent = checked ? "(" + counter.getAttribute("data-template").replace("{0}", checked) + ")" : "";
      });
    };
    all.addEventListener("change", function () {
      boxes().forEach(function (box) { box.checked = all.checked; });
      update();
    });
    boxes().forEach(function (box) { box.addEventListener("change", update); });
    update();
  });

  // Branding: keep the colour picker and hex field in step, apply swatches and preview the colour live.
  // Mail preview: follows the template and header chosen in the form before it is saved.
  document.querySelectorAll("iframe[data-mail-preview]").forEach(function (frame) {
    var scheme = "light";
    var update = function () {
      var params = new URLSearchParams({ scheme: scheme });
      var template = document.querySelector('[data-mail-option="template"]:checked');
      var header = document.querySelector('[data-mail-option="header"]');
      var salutation = document.querySelector('[data-mail-option="salutation"]');
      if (template) params.set("template", template.value);
      if (header) params.set("header", header.value);
      if (salutation) params.set("salutation", salutation.value);
      frame.src = frame.getAttribute("data-mail-preview") + "&" + params.toString();
    };
    document.querySelectorAll("[data-preview-scheme]").forEach(function (link) {
      link.addEventListener("click", function (event) {
        event.preventDefault();
        scheme = link.getAttribute("data-preview-scheme");
        update();
      });
    });
    document.querySelectorAll("[data-mail-option]").forEach(function (input) { input.addEventListener("change", update); });
  });

  document.querySelectorAll("[data-color-field]").forEach(function (group) {
    var text = group.querySelector("input[type=text]");
    var picker = group.querySelector("input[type=color]");
    function preview(value) {
      if (/^#[0-9a-fA-F]{6}$/.test(value)) {
        root.style.setProperty("--tblr-primary", value);
        root.style.setProperty("--tblr-brand", value);
      }
    }
    picker.addEventListener("input", function () { text.value = picker.value; preview(picker.value); });
    text.addEventListener("input", function () { if (/^#[0-9a-fA-F]{6}$/.test(text.value)) picker.value = text.value; preview(text.value); });
    document.querySelectorAll("[data-swatch]").forEach(function (swatch) {
      swatch.addEventListener("click", function () {
        var value = swatch.getAttribute("data-swatch");
        text.value = value; picker.value = value; preview(value);
      });
    });
  });

  // Show the chosen file name and a preview before uploading.
  document.querySelectorAll("input[type=file][data-preview]").forEach(function (input) {
    var target = document.getElementById(input.getAttribute("data-preview"));
    input.addEventListener("change", function () {
      if (!target || !input.files || !input.files[0]) return;
      var url = URL.createObjectURL(input.files[0]);
      target.innerHTML = "";
      var img = document.createElement("img");
      img.src = url; img.alt = "";
      target.appendChild(img);
    });
  });

  // Copy buttons.
  document.querySelectorAll("[data-copy]").forEach(function (button) {
    button.addEventListener("click", function () {
      var source = document.getElementById(button.getAttribute("data-copy"));
      if (!source || !navigator.clipboard) return;
      navigator.clipboard.writeText(source.innerText.trim()).then(function () {
        var label = button.querySelector("[data-copy-label]");
        if (!label) return;
        var original = label.textContent;
        label.textContent = button.getAttribute("data-copied") || original;
        setTimeout(function () { label.textContent = original; }, 2000);
      });
    });
  });

  // Filters that apply as soon as they change. Empty fields are left out so links stay short.
  document.querySelectorAll("[data-autosubmit]").forEach(function (field) {
    field.addEventListener("change", function () {
      if (field.form) field.form.requestSubmit();
    });
  });
  document.querySelectorAll("form[method=get]").forEach(function (form) {
    form.addEventListener("formdata", function (event) {
      var empty = [];
      event.formData.forEach(function (value, key) { if (value === "") empty.push(key); });
      empty.forEach(function (key) { event.formData.delete(key); });
    });
  });

  // Forms that show what they would do while they are filled in. The server decides; only the newest answer is shown.
  var livePreview = function (form, address, result) {
    var timer, request = 0;
    var ask = function () {
      clearTimeout(timer);
      var current = ++request;
      fetch(address, {
        method: "POST", body: new FormData(form), headers: { "X-Requested-With": "fetch" }, credentials: "same-origin", redirect: "error"
      }).then(function (response) {
        if (!response.ok) throw new Error();
        return response.text();
      }).then(function (html) {
        if (current === request) result.innerHTML = html;
      }).catch(function () { /* The server checks again when the form is sent. */ });
    };
    var soon = function (event) {
      // A choice inside the result is sent with the form and changes nothing about it.
      if (event && result.contains(event.target)) return;
      clearTimeout(timer);
      timer = setTimeout(ask, 350);
    };
    form.addEventListener("input", soon);
    form.addEventListener("change", soon);
    return { now: ask, soon: soon };
  };

  // The rule form shows what the rule matches.
  var ruleForm = document.querySelector("form[data-rule-test]");
  var ruleResult = document.querySelector("[data-rule-test-result]");
  if (ruleForm && ruleResult && window.fetch) {
    var ruleTest = livePreview(ruleForm, ruleForm.getAttribute("data-rule-test"), ruleResult);
    var sample = document.getElementById("rule-sample");
    sample.addEventListener("input", ruleTest.soon);
    // Enter in the test field tests; it must not save the rule.
    sample.addEventListener("keydown", function (event) {
      if (event.key === "Enter") { event.preventDefault(); ruleTest.now(); }
    });
  }

  // Schedule forms show their next dates and what saving would start at once.
  document.querySelectorAll("form[data-schedule-preview]").forEach(function (form) {
    var dates = form.querySelector("[data-schedule-result]");
    if (dates && window.fetch) livePreview(form, form.getAttribute("data-schedule-preview"), dates);
  });
})();
