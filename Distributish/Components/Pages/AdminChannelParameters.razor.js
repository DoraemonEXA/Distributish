const editors = new WeakSet();

function startParameterEditor() {
    const root = document.querySelector("[data-channel-parameters]");
    if (!root || editors.has(root)) return;
    editors.add(root);
    const presetCount = root.querySelectorAll(".parameter-preset").length;

    function reindex() {
        const list = root.querySelector("[data-custom-parameters]");
        [...list.querySelectorAll("[data-custom-parameter]")].forEach((row, offset) => {
            const index = presetCount + offset;
            for (const field of row.querySelectorAll("[data-field]")) {
                field.name = `Parameters.Rows[${index}].${field.dataset.field}`;
            }
        });
    }

    function replaceValueControl(row, type) {
        const host = row.querySelector("[data-parameter-value]");
        const oldControl = host.querySelector("[data-field='Value']");
        const oldValue = oldControl?.value ?? "";
        let control;
        if (type === "boolean") {
            control = document.createElement("select");
            for (const choice of ["true", "false"]) {
                const option = document.createElement("option");
                option.value = choice;
                option.textContent = choice;
                control.append(option);
            }
            control.value = oldValue === "false" ? "false" : "true";
        } else if (type === "integer") {
            control = document.createElement("input");
            control.type = "number";
            control.step = "1";
            control.value = /^-?\d+$/.test(oldValue) ? oldValue : "";
        } else {
            control = document.createElement("textarea");
            control.value = oldValue;
        }
        control.dataset.field = "Value";
        oldControl.replaceWith(control);
        reindex();
        control.focus();
    }

    function onClick(event) {
        const add = event.target.closest("[data-add-parameter]");
        if (add) {
            const template = root.querySelector("[data-parameter-template]");
            const row = template.content.firstElementChild.cloneNode(true);
            root.querySelector("[data-custom-parameters]").append(row);
            reindex();
            row.querySelector("[data-parameter-key]").focus();
            return;
        }
        const remove = event.target.closest("[data-remove-parameter]");
        if (remove) {
            remove.closest("[data-custom-parameter]").remove();
            reindex();
        }
    }

    function onChange(event) {
        if (event.target.matches("[data-parameter-type]")) {
            replaceValueControl(event.target.closest("[data-custom-parameter]"), event.target.value);
        }
    }

    function onSubmit(event) {
        if (!event.target.matches("[data-parameter-form]")) return;
        const seen = new Set();
        for (const keyInput of event.target.querySelectorAll("[data-parameter-key]")) {
            const key = keyInput.value;
            if (!seen.has(key)) {
                seen.add(key);
                continue;
            }
            event.preventDefault();
            const error = root.querySelector("[data-parameter-error]");
            error.textContent = root.dataset.copyDuplicate;
            error.hidden = false;
            keyInput.focus();
            break;
        }
    }

    root.addEventListener("click", onClick);
    root.addEventListener("change", onChange);
    root.addEventListener("submit", onSubmit);
}

startParameterEditor();
window.Blazor.addEventListener("enhancednavigationend", startParameterEditor);
