let currentPage;
let navigating = false;
let librariesPromise;

async function start() {
    const root = document.getElementById("package-upload");
    if (currentPage && currentPage.root !== root) {
        currentPage.dispose();
        currentPage = undefined;
    }
    if (!root) return;

    try {
        await ensureLibraries();
        if (root.isConnected) {
            currentPage ??= initialize(root);
            await currentPage.refresh();
        }
    } catch (error) {
        if (root.isConnected) {
            const target = root.querySelector("[data-upload-error]");
            target.textContent = currentPage ? error.message : root.dataset.copyLibraryError;
            target.hidden = false;
        }
    }
}

start();
window.Blazor.addEventListener("enhancednavigationstart", () => { navigating = true; });
window.Blazor.addEventListener("enhancednavigationend", () => {
    navigating = false;
    start();
});

function getReviewControls() {
    return {
        discardSummary: document.querySelector("[data-discard-file-summary]"),
        build: document.getElementById("build"),
        platform: document.getElementById("edit-platform"),
        architecture: document.getElementById("edit-architecture"),
        version: document.getElementById("version"),
        notes: document.getElementById("notes"),
        externalUrl: document.getElementById("external-url"),
        editForm: document.querySelector('form[data-edit-conflict]'),
        editRevision: document.querySelector('input[name="Edit.ExpectedRevision"]'),
        discardRevision: document.querySelector("[data-discard-revision]"),
        discardDescription: document.querySelector("[data-discard-description]"),
        discardButton: document.querySelector("[data-discard-button]"),
        draftTitles: document.querySelectorAll("[data-draft-title]"),
        headingVersion: document.querySelector("[data-heading-version]"),
        headingTarget: document.querySelector("[data-heading-target]"),
        targetLockHelp: document.querySelector("[data-target-lock-help]"),
        publishArtifact: document.querySelector("[data-publish-artifact]"),
        publishNoArtifact: document.querySelector("[data-publish-no-artifact]"),
        publishArtifactName: document.querySelector("[data-publish-artifact-name]"),
        publishArtifactSize: document.querySelector("[data-publish-artifact-size]"),
        publishArtifactSha: document.querySelector("[data-publish-artifact-sha]"),
        publishRevision: document.querySelector("[data-publish-revision]"),
        publishButton: document.querySelector("[data-publish-button]"),
        publishUploadNotice: document.querySelector("[data-publish-upload-notice]"),
        publishChannel: document.querySelector("[data-publish-channel]"),
        publishTarget: document.querySelector("[data-publish-target]"),
        publishVersion: document.querySelector("[data-publish-version]"),
        publishBuild: document.querySelector("[data-publish-build]"),
        publishNotes: document.querySelector("[data-publish-notes]"),
        publishExternal: document.querySelector("[data-publish-external]"),
        publishUrl: document.querySelector("[data-publish-url]"),
        publishInspectionWarning: document.querySelector("[data-publish-inspection-warning]"),
    };
}

function initialize(container) {
    const elements = {
        file: container.querySelector("[data-package-file]"),
        fileLabel: container.querySelector("[data-file-label]"),
        selection: container.querySelector("[data-file-selection]"),
        cancel: container.querySelector("[data-cancel-upload]"),
        remove: container.querySelector("[data-remove-artifact]"),
        artifact: container.querySelector("[data-current-artifact]"),
        noArtifact: container.querySelector("[data-no-artifact]"),
        artifactName: container.querySelector("[data-artifact-name]"),
        artifactSize: container.querySelector("[data-artifact-size]"),
        artifactSha: container.querySelector("[data-artifact-sha]"),
        status: container.querySelector("[data-upload-status]"),
        statusLabel: container.querySelector("[data-status-label]"),
        statusBytes: container.querySelector("[data-status-bytes]"),
        statusDetail: container.querySelector("[data-status-detail]"),
        progress: container.querySelector("[data-upload-progress]"),
        error: container.querySelector("[data-upload-error]"),
        success: container.querySelector("[data-upload-success]"),
        inspectionCard: container.querySelector("[data-inspection-card]"),
        inspectionSummary: container.querySelector("[data-inspection-summary]"),
        inspectionFormat: container.querySelector("[data-inspection-format]"),
        inspectionValues: container.querySelector("[data-inspection-values]"),
        inspectionWarnings: container.querySelector("[data-inspection-warnings]"),
        inspectArtifact: container.querySelector("[data-inspect-artifact]"),
    };

    const config = {
        draftId: container.dataset.draftId,
        draftApi: container.dataset.draftApi,
        createApi: container.dataset.createApi,
        uploadApi: container.dataset.uploadApi,
        maxBytes: Number(container.dataset.maxBytes),
        token: container.querySelector('input[name="__RequestVerificationToken"]')?.value ?? "",
    };

    let draft;
    let session;
    let upload;
    let pollTimer;
    let hashing = false;
    let disposed = false;
    let suppressUploadError = false;
    let verificationAttempt;
    let requestedReviewRevision;
    let editorSnapshot;
    const isResource = Boolean(container.dataset.resourceVersion);
    const purpose = document.getElementById("purpose");
    const patchFields = container.querySelector("[data-patch-fields]");
    if (purpose) purpose.onchange = () => { patchFields.hidden = purpose.value !== "patch"; };
    if (elements.inspectArtifact) {
        elements.inspectArtifact.onclick = async () => {
            if (!draft?.currentArtifact) return;
            clearMessages();
            elements.inspectArtifact.disabled = true;
            elements.inspectArtifact.textContent = copy("inspecting");
            try {
                await request(config.draftApi + "/inspect-artifact", {
                    method: "POST",
                    headers: { "Content-Type": "application/json" },
                    body: JSON.stringify({ expectedRevision: draft.revision }),
                });
                await loadDraft();
            } catch (error) {
                showError(error.message);
                await loadDraft().catch(() => {});
            } finally {
                elements.inspectArtifact.disabled = false;
                elements.inspectArtifact.textContent = copy("inspectPackage");
            }
        };
    }
    const handleVisibilityChange = () => {
        if (document.visibilityState === "visible" && session && isProcessing(session.status)) {
            pollSession();
        }
    };

    elements.file.addEventListener("change", async () => {
        const file = elements.file.files?.[0];
        if (!file) {
            return;
        }

        clearMessages();
        if (file.size > config.maxBytes) {
            showError(copy("tooLarge"));
            elements.file.value = "";
            return;
        }
        // Retain the File object while allowing the same path to trigger a later change event.
        elements.file.value = "";

        try {
            hashing = true;
            setControlsDisabled(true);
            elements.selection.textContent = file.name;
            // A save while hashing can change the reviewed build or resource version.
            const target = selectedUploadTarget();
            const sha256 = await hashFile(file, (percent, processed) => {
                if (disposed) {
                    return;
                }
                renderStatus(copy("hashing", percent), percent, processed, file.size, "");
            });
            if (disposed) {
                return;
            }
            const reserved = await createSession(file, sha256, target);
            if (disposed) return;
            session = reserved;
            if (normalizeStatus(session.status) === "uploading") {
                if (session.direct) startDirect(file, session);
                else startUpload(file, sha256, session);
            } else if (isProcessing(session.status)) {
                schedulePoll();
            }
            renderSession(session);
        } catch (error) {
            showError(error.status === 409 ? copy("fileMismatch") : error.message);
            setControlsDisabled(false);
        } finally {
            hashing = false;
        }
    });

    elements.cancel.addEventListener("click", async () => {
        if (!session || !window.confirm(copy("cancelConfirm"))) {
            return;
        }

        clearMessages();
        elements.cancel.disabled = true;
        try {
            await request(config.uploadApi + "/" + session.id, { method: "DELETE" });
            if (disposed) {
                return;
            }
            suppressUploadError = true;
            const activeUpload = upload;
            upload = undefined;
            await activeUpload?.abort();
            session = undefined;
            await loadDraft();
        } catch (error) {
            if (disposed) {
                return;
            }
            showError(error.message);
        } finally {
            elements.cancel.disabled = false;
        }
    });

    elements.remove.addEventListener("click", async () => {
        if (!draft?.currentArtifact || !window.confirm(copy("removeConfirm"))) {
            return;
        }

        clearMessages();
        elements.remove.disabled = true;
        try {
            await request(config.draftApi + "/artifact?expectedRevision=" + encodeURIComponent(draft.revision), {
                method: "DELETE",
            });
            if (disposed) {
                return;
            }
            await loadDraft();
        } catch (error) {
            if (disposed) {
                return;
            }
            showError(error.message);
            await loadDraft();
        } finally {
            elements.remove.disabled = false;
        }
    });

    document.addEventListener("visibilitychange", handleVisibilityChange);

    async function refresh() {
        // The uploader is permanent for this draft. The surrounding forms are server-rendered.
        Object.assign(elements, getReviewControls());
        if (elements.editForm?.dataset.editConflict !== "true") {
            editorSnapshot = readEditor();
        }
        for (const button of document.querySelectorAll("[data-remove-patch]")) {
            button.onclick = async () => {
                try {
                    await request(config.draftApi + "/patches/" + button.dataset.removePatch
                        + "?expectedRevision=" + container.dataset.reviewRevision, { method: "DELETE" });
                    await loadDraft();
                } catch (error) { showError(error.message); }
            };
        }
        await loadDraft();
    }

    async function loadDraft() {
        const loadedDraft = await request(config.draftApi);
        const reviewedRevision = Number(container.dataset.reviewRevision);
        if (disposed || loadedDraft.revision < reviewedRevision || (draft && loadedDraft.revision < draft.revision)) {
            return;
        }
        if (isResource && loadedDraft.revision > reviewedRevision) {
            // A form navigation already in flight will refresh the review when it completes.
            if (!navigating && requestedReviewRevision !== loadedDraft.revision) {
                requestedReviewRevision = loadedDraft.revision;
                window.Blazor.navigateTo(location.href, { replaceHistoryEntry: true });
            }
            return;
        }
        draft = loadedDraft;
        const editorPristine = syncEditor(loadedDraft);
        container.dataset.build = String(loadedDraft.build);
        if (!isResource) {
            const title = copy("draftTitle", draft.displayVersion);
            for (const element of elements.draftTitles) element.textContent = title;
            elements.headingVersion.textContent = copy("headingBuild", draft.build);
        }
        if (elements.headingTarget) elements.headingTarget.textContent = loadedDraft.platform + " / " + loadedDraft.architecture;
        if (editorPristine && !isResource) {
            elements.discardButton.textContent = copy("discardButton", loadedDraft.build);
            if (elements.discardRevision) elements.discardRevision.value = String(loadedDraft.revision);
            if (elements.discardDescription) {
                elements.discardDescription.textContent = copy("discardBuild", loadedDraft.build,
                    loadedDraft.platform + " / " + loadedDraft.architecture);
            }
        }
        if (purpose) purpose.disabled = Boolean(draft.activeUpload);
        if (purpose && draft.activeUpload) {
            const activePatch = draft.activeUpload.patch;
            purpose.value = activePatch ? "patch" : "full";
            patchFields.hidden = !activePatch;
            if (activePatch) {
                document.getElementById("source-version").value = container.dataset.activeSource;
                document.getElementById("source-sha").value = activePatch.sourceSha256;
                document.getElementById("patch-format").value = activePatch.format;
            }
        }
        updateBuildLock(Boolean(draft.activeUpload));
        renderArtifact(draft.currentArtifact);

        if (hashing || upload) {
            // The local transfer owns the file, progress display and completion polling.
            renderDiscardSummary();
            renderPublishReview();
            return;
        }
        session = uploadToDisplay(draft);
        if (session) {
            renderSession(session);
            if (session.direct && session.sealed && session.status === "uploading" && verificationAttempt !== session.id) {
                startDirect(null, session);
            } else if (isProcessing(session.status)) {
                schedulePoll();
            }
        } else {
            renderIdle();
        }
        renderDiscardSummary();
        renderPublishReview();
    }

    function selectedUploadTarget() {
        const target = isResource
            ? { resourceVersion: container.dataset.resourceVersion }
            : {
                build: draft?.build ?? container.dataset.build,
                platform: draft?.platform ?? container.dataset.platform,
                architecture: draft?.architecture ?? container.dataset.architecture,
            };
        if (purpose?.value === "patch") {
            target.patch = {
                sourceVersion: document.getElementById("source-version").value,
                sourceSha256: document.getElementById("source-sha").value.trim(),
                format: document.getElementById("patch-format").value.trim(),
            };
        }
        return target;
    }

    function createSession(file, sha256, target) {
        return request(config.createApi, {
            method: "POST",
            headers: { "Content-Type": "application/json" },
            body: JSON.stringify({
                fileName: file.name,
                length: file.size,
                preferDirect: true,
                sha256,
                ...target,
            }),
        });
    }

    async function startDirect(file, reserved) {
        const controller = new AbortController();
        const signal = controller.signal;
        upload = { abort: async () => controller.abort() };
        verificationAttempt = reserved.id;
        const api = config.uploadApi + "/" + reserved.id + "/multipart";
        const length = Number(reserved.length ?? reserved.declaredLength);
        window.clearTimeout(pollTimer);
        try {
            let step = await request(api + "/next?checkCors=true", { method: "POST", signal });
            while (step.putUrl) {
                if (!file) throw new Error(copy("fileMismatch"));
                // An untyped slice avoids extra CORS headers. Fetch supplies the signed content length.
                const response = await fetch(step.putUrl, {
                    method: "PUT", body: file.slice(step.offset, step.offset + step.length),
                    credentials: "omit", redirect: "error", referrerPolicy: "no-referrer", signal,
                });
                if (!response.ok) throw new Error(copy("bucketError"));
                const written = step.offset + step.length;
                const percent = length ? Math.floor(written / length * 100) : 100;
                renderStatus(copy("uploading", percent), percent, written, length, expiryText(reserved));
                step = await request(api + "/next", { method: "POST", signal });
            }
            if (step.verifyUrl) {
                renderStatus(copy("bucketVerify"), 100, length, length, expiryText(reserved));
                const response = await fetch(step.verifyUrl, {
                    credentials: "omit", redirect: "error", referrerPolicy: "no-referrer", signal, cache: "no-store",
                });
                if (!response.ok || !response.body) throw new Error(copy("bucketError"));
                const hasher = await window.hashwasm.createSHA256();
                hasher.init();
                const reader = response.body.getReader();
                let received = 0;
                while (true) {
                    const { value, done } = await reader.read();
                    if (done) break;
                    received += value.length;
                    if (received > length) {
                        await reader.cancel();
                        throw new Error(copy("fileMismatch"));
                    }
                    hasher.update(value);
                }
                if (received !== length) throw new Error(copy("bucketError"));
                step = await request(api + "/verify", { method: "POST", signal,
                    headers: { "Content-Type": "application/json" }, body: JSON.stringify({ sha256: hasher.digest() }) });
            }
            if (!step.done) throw new Error(copy("networkError"));
            if (!disposed && !signal.aborted) {
                upload = undefined;
                await pollSession();
            }
        } catch (error) {
            if (disposed || signal.aborted) return;
            upload = undefined;
            setControlsDisabled(false);
            await loadDraft().catch(() => {});
            showError(error instanceof TypeError ? copy("bucketError") : error.message);
        }
    }

    function startUpload(file, sha256, uploadSession) {
        suppressUploadError = false;
        const options = {
            endpoint: uploadSession.uploadUrl,
            chunkSize: 8 * 1024 * 1024,
            retryDelays: [0, 1000, 3000, 5000],
            headers: antiforgeryHeaders(),
            metadata: {
                sessionId: uploadSession.id,
                releaseId: config.draftId,
                filename: uploadSession.fileName ?? file.name,
                sha256,
            },
            fingerprint: () => Promise.resolve(
                "distributish/" + config.draftId + "/" + file.size + "/" + sha256,
            ),
            removeFingerprintOnSuccess: true,
            onProgress(bytesUploaded, bytesTotal) {
                if (disposed || session?.id !== uploadSession.id) {
                    return;
                }
                const percent = bytesTotal === 0 ? 100 : Math.floor(bytesUploaded / bytesTotal * 100);
                renderStatus(copy("uploading", percent), percent, bytesUploaded, bytesTotal, expiryText(uploadSession));
            },
            onError() {
                if (disposed || suppressUploadError || session?.id !== uploadSession.id) {
                    return;
                }
                recoverAfterUploadError(uploadSession);
            },
            onShouldRetry(error) {
                const status = error.originalResponse?.getStatus?.() ?? 0;
                return status === 0 || status >= 500;
            },
            onSuccess() {
                if (disposed || session?.id !== uploadSession.id) {
                    return;
                }
                upload = undefined;
                renderStatus(copy("verifying"), 100, file.size, file.size, "");
                pollSession();
            },
        };

        if (uploadSession.resourceUrl) {
            options.uploadUrl = uploadSession.resourceUrl;
        }

        upload = new window.tus.Upload(file, options);
        upload.start();
        elements.cancel.hidden = false;
    }

    async function recoverAfterUploadError(uploadSession) {
        const requestedSessionId = uploadSession.id;
        try {
            const loadedSession = await request(config.uploadApi + "/" + requestedSessionId);
            if (disposed || suppressUploadError || session?.id !== requestedSessionId) {
                return;
            }

            upload = undefined;
            session = loadedSession;
            renderSession(loadedSession);
            if (isProcessing(loadedSession.status)) {
                if (normalizeStatus(loadedSession.status) === "uploading") {
                    setControlsDisabled(false);
                    showError(copy("networkError"));
                }
                schedulePoll();
                return;
            }

            setControlsDisabled(false);
            await loadDraft();
        } catch {
            if (disposed || suppressUploadError || session?.id !== requestedSessionId) {
                return;
            }
            upload = undefined;
            setControlsDisabled(false);
            showError(copy("networkError"));
        }
    }

    async function pollSession() {
        if (!session || upload) {
            return;
        }
        const requestedSessionId = session.id;
        window.clearTimeout(pollTimer);
        try {
            const loadedSession = await request(config.uploadApi + "/" + requestedSessionId);
            if (disposed || session?.id !== requestedSessionId) {
                return;
            }
            session = loadedSession;
            renderSession(loadedSession);
            if (isProcessing(loadedSession.status)) {
                schedulePoll();
                return;
            }

            setControlsDisabled(false);
            if (normalizeStatus(loadedSession.status) === "ready") {
                await loadDraft();
            } else if (normalizeStatus(loadedSession.status) === "failed") {
                await loadDraft();
            } else if (normalizeStatus(loadedSession.status) === "expired") {
                await loadDraft();
            } else if (normalizeStatus(loadedSession.status) === "cancelled") {
                await loadDraft();
            }
        } catch (error) {
            if (disposed || session?.id !== requestedSessionId) {
                return;
            }
            showError(error.message);
            schedulePoll();
        }
    }

    function schedulePoll() {
        window.clearTimeout(pollTimer);
        pollTimer = window.setTimeout(pollSession, 1500);
    }

    function renderSession(value) {
        const status = normalizeStatus(value.status);
        const length = Number(value.length ?? value.declaredLength ?? 0);
        const offset = Number(value.offset ?? 0);
        const percent = length === 0 ? 100 : Math.floor(offset / length * 100);
        let label;
        if (status === "uploading") {
            label = copy("uploading", percent);
        } else if (status === "verifying") {
            label = copy("verifying");
        } else if (status === "waitingretry") {
            label = copy("waitingRetry");
        } else if (status === "ready") {
            label = copy("ready");
        } else if (status === "failed") {
            label = copy("failed");
        } else if (status === "cancelled") {
            label = copy("cancelled");
        } else if (status === "expired") {
            label = copy("expired");
        } else {
            label = value.status;
        }

        const complete = ["verifying", "waitingretry", "ready"].includes(status);
        renderStatus(
            label,
            complete ? 100 : percent,
            complete ? length : offset,
            length,
            isProcessing(status) ? expiryText(value) : "",
        );
        elements.cancel.hidden = !isProcessing(status);
        elements.selection.textContent = value.fileName ?? elements.selection.textContent;
        elements.file.disabled = Boolean(upload) || status === "verifying" || status === "waitingretry";
        elements.fileLabel.closest("label")?.classList.toggle("is-disabled", elements.file.disabled);
        updateBuildLock(isProcessing(status));
        renderDiscardSummary();
        renderPublishReview();
        if (isTerminal(status)) {
            clearMessages();
        }
    }

    function renderArtifact(artifact) {
        const exists = Boolean(artifact);
        elements.artifact.hidden = !exists;
        elements.noArtifact.hidden = exists;
        if (artifact) {
            elements.artifactName.textContent = artifact.fileName;
            elements.artifactSize.textContent = formatBytes(artifact.length);
            elements.artifactSha.textContent = artifact.sha256;
        }
        renderInspection(artifact?.inspection);
    }

    function renderIdle() {
        setControlsDisabled(false);
        elements.status.hidden = true;
        elements.cancel.hidden = true;
        elements.selection.textContent = "";
        updateBuildLock(Boolean(draft?.activeUpload));
        renderDiscardSummary();
    }

    function renderStatus(label, percent, completed, total, detail) {
        elements.status.hidden = false;
        elements.statusLabel.textContent = label;
        elements.statusBytes.textContent = copy("bytes", formatBytes(completed), formatBytes(total));
        elements.progress.value = Math.max(0, Math.min(100, percent));
        elements.statusDetail.textContent = detail;
    }

    function renderDiscardSummary() {
        if (!elements.discardSummary) {
            return;
        }
        const parts = [];
        if (draft?.currentArtifact) {
            parts.push(copy("currentPackage") + ": " + draft.currentArtifact.fileName);
        }
        if (session && isProcessing(session.status)) {
            const length = Number(session.length ?? session.declaredLength ?? 0);
            const offset = Number(session.offset ?? 0);
            const percent = length === 0 ? 100 : Math.floor(offset / length * 100);
            parts.push(copy("uploadProgress") + ": " + (session.fileName ?? "") + " (" + percent + "%)");
        }
        elements.discardSummary.textContent = parts.length ? parts.join(" · ") : copy("noPackage");
    }

    function renderPublishReview() {
        if (draft && draft.revision < Number(container.dataset.reviewRevision)) return;
        const artifact = draft?.currentArtifact;
        const uploadActive = Boolean(session && isProcessing(session.status));
        const canDownload = Boolean(artifact || (!isResource && draft?.externalUrl));
        if (draft) {
            if (elements.publishChannel) elements.publishChannel.textContent = draft.channelId;
            if (elements.publishTarget) elements.publishTarget.textContent = draft.platform + " / " + draft.architecture;
            if (elements.publishVersion) elements.publishVersion.textContent = isResource ? draft.runtimeVersion : draft.displayVersion;
            if (elements.publishBuild) elements.publishBuild.textContent = (isResource ? container.dataset.resourceVersion : draft.build);
            if (elements.publishNotes) elements.publishNotes.textContent = draft.releaseNotes || copy("noReleaseNotes");
            if (elements.publishExternal) elements.publishExternal.hidden = !draft.externalUrl;
            if (elements.publishUrl) elements.publishUrl.textContent = draft.externalUrl || "";
            if (elements.publishButton) elements.publishButton.textContent = copy("publishBuild", isResource ? container.dataset.resourceVersion : draft.build);
        }
        if (elements.publishArtifact) {
            elements.publishArtifact.hidden = !artifact;
        }
        if (elements.publishNoArtifact) {
            elements.publishNoArtifact.hidden = canDownload;
        }
        if (artifact) {
            if (elements.publishArtifactName) elements.publishArtifactName.textContent = artifact.fileName;
            if (elements.publishArtifactSize) {
                const exactLength = new Intl.NumberFormat().format(Number(artifact.length));
                elements.publishArtifactSize.textContent = copy("byteLength", exactLength);
            }
            if (elements.publishArtifactSha) elements.publishArtifactSha.textContent = artifact.sha256;
        }
        if (elements.publishButton) {
            elements.publishButton.disabled = !canDownload || uploadActive || (isResource && !draft?.compatibleInstallers?.length);
        }
        if (elements.publishUploadNotice) {
            elements.publishUploadNotice.hidden = !uploadActive;
        }
        renderInspectionMismatch();
        // Bind the revision only after every reviewed field reflects the same loaded draft.
        if (elements.publishRevision && draft) {
            elements.publishRevision.value = String(draft.revision);
        }
    }

    function updateBuildLock(locked) {
        if (!elements.build) {
            return;
        }
        if (isResource) locked = Boolean(draft?.activeUpload || draft?.patches?.length);
        elements.build.readOnly = locked;
        elements.build.setAttribute("aria-disabled", String(locked));
        if (!isResource) {
            for (const input of [elements.platform, elements.architecture]) {
                if (!input) continue;
                input.readOnly = locked;
                input.setAttribute("aria-disabled", String(locked));
            }
            if (elements.targetLockHelp) elements.targetLockHelp.hidden = !locked;
        }
    }

    function syncEditor(next) {
        if (isResource) {
            return true;
        }
        if (!editorSnapshot && elements.editForm?.dataset.editConflict === "true") return false;
        const current = readEditor();
        const pristine = !editorSnapshot || editorValuesEqual(current, editorSnapshot);
        if (!pristine) return false;
        elements.platform.value = String(next.platform ?? "");
        elements.architecture.value = String(next.architecture ?? "");
        elements.version.value = String(next.displayVersion ?? "");
        elements.build.value = String(next.build ?? "");
        if (elements.notes) elements.notes.value = String(next.releaseNotes ?? "");
        if (elements.externalUrl) elements.externalUrl.value = String(next.externalUrl ?? "");
        if (elements.editRevision) elements.editRevision.value = String(next.revision);
        editorSnapshot = readEditor();
        return true;
    }

    function readEditor() {
        if (!elements.platform) return null;
        return {
            platform: elements.platform.value,
            architecture: elements.architecture.value,
            displayVersion: elements.version?.value ?? "",
            build: elements.build?.value ?? "",
            releaseNotes: elements.notes?.value ?? "",
            externalUrl: elements.externalUrl?.value ?? "",
        };
    }

    function editorValuesEqual(left, right) {
        if (!left || !right) return left === right;
        return Object.keys(left).every(key => left[key] === right[key]);
    }

    function renderInspection(inspection) {
        if (!elements.inspectionCard) return;
        const hasArtifact = Boolean(draft?.currentArtifact);
        const inspectable = /\.(apk|exe)$/i.test(draft?.currentArtifact?.fileName ?? "");
        elements.inspectionCard.hidden = !hasArtifact || (!inspection && !inspectable);
        if (elements.inspectionCard.hidden) return;
        elements.inspectArtifact.hidden = !inspectable
            || Boolean(inspection && inspection.status !== "failed");
        elements.inspectArtifact.disabled = Boolean(draft.activeUpload);
        elements.inspectionValues.replaceChildren();
        elements.inspectionWarnings.replaceChildren();
        if (!inspection) {
            elements.inspectionFormat.textContent = "";
            elements.inspectionSummary.textContent = "";
            return;
        }
        elements.inspectionFormat.textContent = String(inspection.format ?? "").toUpperCase();
        let summary = "";
        if (inspection.conflictReleaseId) summary = copy("inspectionConflict");
        else if (inspection.status !== "detected") summary = copy("inspectionFailed");
        else if (inspection.appliedChanges?.length) summary = copy("inspectionApplied");
        else if (inspection.format === "exe") summary = copy("inspectionAdvisory");
        elements.inspectionSummary.textContent = summary;
        if (inspection.conflictReleaseId) {
            const link = document.createElement("a");
            link.href = "/admin/drafts/" + encodeURIComponent(inspection.conflictReleaseId);
            link.textContent = copy("viewConflict");
            elements.inspectionSummary.append(" ", link);
        }
        for (const change of inspection.appliedChanges ?? []) {
            const item = document.createElement("p");
            item.className = "form-success";
            item.textContent = copy("autoChanged", inspectionFieldName(change.field), change.before, change.after);
            elements.inspectionWarnings.append(item);
        }
        addInspectionValue("detectedPlatform", inspection.suggestedPlatform, "platform");
        addInspectionValue("detectedArchitecture", inspection.suggestedArchitecture, "architecture");
        addInspectionValue("detectedVersion", inspection.suggestedDisplayVersion, "version");
        addInspectionValue("detectedBuild", inspection.suggestedBuild, "build");
        addInspectionValue("packageId", inspection.packageId);
        addInspectionValue("nativeArchitectures", inspection.supportedAbis?.join(", "));
        for (const warning of inspection.warnings ?? []) {
            const item = document.createElement("p");
            item.className = "notice";
            item.textContent = inspectionWarning(warning);
            elements.inspectionWarnings.append(item);
        }
    }

    function addInspectionValue(label, value, target) {
        if (value === null || value === undefined || value === "") return;
        const row = document.createElement("div");
        const term = document.createElement("dt");
        const detail = document.createElement("dd");
        term.textContent = copy(label);
        detail.textContent = String(value);
        if (target) {
            const input = elements[target];
            if (input && input.value !== String(value)) {
                const apply = document.createElement("button");
                apply.type = "button";
                apply.className = "button-link";
                apply.textContent = copy("useDetected");
                apply.disabled = input.readOnly;
                apply.onclick = () => {
                    if (input.readOnly) return;
                    input.value = String(value);
                    input.focus();
                };
                detail.append(" ", apply);
            }
        }
        row.append(term, detail);
        elements.inspectionValues.append(row);
    }

    function renderInspectionMismatch() {
        if (!elements.publishInspectionWarning) return;
        const inspection = draft?.currentArtifact?.inspection;
        const messages = [];
        if (inspection?.format === "apk" && inspection.status === "detected" && !inspection.isSplit) {
            if (inspection.suggestedBuild != null && String(draft.build) !== String(inspection.suggestedBuild)) {
                messages.push(copy("apkBuildMismatch"));
            }
            if (draft.platform !== "android" || draft.architecture !== "universal") {
                messages.push(copy("apkTargetMismatch"));
            }
        }
        elements.publishInspectionWarning.replaceChildren();
        for (const message of messages) {
            const paragraph = document.createElement("p");
            paragraph.textContent = message;
            elements.publishInspectionWarning.append(paragraph);
        }
        elements.publishInspectionWarning.hidden = messages.length === 0;
    }

    function inspectionFieldName(field) {
        const normalized = String(field).replaceAll("_", "").toLowerCase();
        const names = {
            platform: "fieldPlatform", architecture: "fieldArchitecture", build: "fieldBuild",
            displayversion: "fieldDisplayVersion",
        };
        return copy(names[normalized] ?? "fieldDisplayVersion") || String(field);
    }

    function inspectionWarning(code) {
        const messages = {
            unsupported_format: "warningUnsupportedFormat",
            split_apk_unsupported: "warningSplitApk",
            single_native_abi: "warningSingleAbi",
            version_code_unavailable: "warningVersionCode",
            version_name_resource_unresolved: "warningVersionName",
            package_id_unavailable: "warningPackageId",
            product_version_unavailable: "warningProductVersion",
            pe_architecture_unknown: "warningPeArchitecture",
            invalid_version_resource: "warningVersionResource",
            inspection_read_failed: "warningInspectionRead",
        };
        const message = messages[code];
        return message ? copy(message) : copy("warningInvalidPackage");
    }

    function setControlsDisabled(disabled) {
        elements.file.disabled = disabled;
        elements.fileLabel.closest("label")?.classList.toggle("is-disabled", disabled);
        if (!hashing) {
            elements.cancel.disabled = disabled;
        }
    }

    async function request(url, options = {}) {
        const headers = new Headers(options.headers);
        for (const [key, value] of Object.entries(antiforgeryHeaders())) {
            headers.set(key, value);
        }
        headers.set("Accept", "application/json");
        const response = await fetch(url, { ...options, headers, cache: "no-store" });
        if (!response.ok) {
            let message = copy("networkError");
            try {
                const problem = JSON.parse(await response.text());
                if (problem.code === "directUnavailable") {
                    message = copy("bucketUnavailable");
                } else if (problem.code === "bucketCors") {
                    message = copy("bucketCors", problem.method, problem.bucketHost, problem.bucketStatus, problem.origin);
                } else if (!document.documentElement.lang.toLowerCase().startsWith("zh")) {
                    message = problem.detail || problem.title || message;
                }
            } catch {
                // Keep the localized fallback.
            }
            const error = new Error(message);
            error.status = response.status;
            throw error;
        }
        const body = await response.text();
        if (!body) {
            return undefined;
        }
        return parseExactJson(body, copy("exactBuildUnsupported"));
    }

    function antiforgeryHeaders() {
        return config.token ? { RequestVerificationToken: config.token } : {};
    }

    function clearMessages() {
        elements.error.hidden = true;
        elements.success.hidden = true;
    }

    function showError(message) {
        elements.error.textContent = message;
        elements.error.hidden = false;
        elements.success.hidden = true;
    }

    function showSuccess(message) {
        elements.success.textContent = message;
        elements.success.hidden = false;
        elements.error.hidden = true;
    }

    function copy(name, ...values) {
        const dataName = "copy" + name.charAt(0).toUpperCase() + name.slice(1);
        const template = container.dataset[dataName] ?? "";
        return values.reduce(
            (result, value, index) => result.replaceAll("{" + index + "}", String(value)),
            template,
        );
    }

    function dispose() {
        disposed = true;
        suppressUploadError = true;
        window.clearTimeout(pollTimer);
        document.removeEventListener("visibilitychange", handleVisibilityChange);
        upload?.abort().catch(() => {});
    }

    return { root: container, refresh, dispose };
}

function ensureLibraries() {
    if (!librariesPromise) {
        const module = document.getElementById("admin-draft-module");
        librariesPromise = Promise.all([
            loadScript(module?.dataset.tusSrc, () => Boolean(window.tus)),
            loadScript(module?.dataset.hashSrc, () => Boolean(window.hashwasm)),
        ]);
    }
    return librariesPromise;
}

function loadScript(source, isLoaded) {
    if (isLoaded()) {
        return Promise.resolve();
    }
    if (!source) {
        return Promise.reject(new Error("The upload library could not be loaded."));
    }

    return new Promise((resolve, reject) => {
        const script = document.createElement("script");
        script.src = source;
        script.onload = () => isLoaded()
            ? resolve()
            : reject(new Error("The upload library could not be initialized."));
        script.onerror = () => reject(new Error("The upload library could not be loaded."));
        document.head.appendChild(script);
    });
}

async function hashFile(file, onProgress) {
    const hasher = await window.hashwasm.createSHA256();
    hasher.init();
    const chunkSize = 8 * 1024 * 1024;
    for (let offset = 0; offset < file.size; offset += chunkSize) {
        const chunk = new Uint8Array(await file.slice(offset, offset + chunkSize).arrayBuffer());
        hasher.update(chunk);
        const processed = Math.min(file.size, offset + chunk.length);
        onProgress(Math.floor(processed / file.size * 100), processed);
    }
    if (file.size === 0) {
        onProgress(100, 0);
    }
    return hasher.digest();
}

function normalizeStatus(status) {
    return String(status ?? "").replaceAll("_", "").replaceAll("-", "").toLowerCase();
}

function isProcessing(status) {
    return ["uploading", "verifying", "waitingretry"].includes(normalizeStatus(status));
}

function isTerminal(status) {
    return ["ready", "failed", "cancelled", "expired"].includes(normalizeStatus(status));
}

function uploadToDisplay({ activeUpload, lastUpload, currentArtifact }) {
    if (activeUpload) {
        return activeUpload;
    }
    if (!lastUpload || !isTerminal(lastUpload.status)) {
        return null;
    }
    // A ready session stays in upload history even after its package is removed.
    if (normalizeStatus(lastUpload.status) === "ready"
        && (!currentArtifact || lastUpload.artifact?.id !== currentArtifact.id)) {
        return null;
    }
    return lastUpload;
}

function expiryText(session) {
    if (!session.expiresAtUtc) {
        return "";
    }
    const date = new Date(session.expiresAtUtc);
    if (Number.isNaN(date.valueOf())) {
        return "";
    }
    const root = document.getElementById("package-upload");
    const template = root?.dataset.copyExpires ?? "Expires {0}";
    return template.replace("{0}", new Intl.DateTimeFormat(undefined, {
        dateStyle: "medium",
        timeStyle: "short",
    }).format(date));
}

function formatBytes(value) {
    const bytes = Number(value);
    if (!Number.isFinite(bytes) || bytes <= 0) {
        return "0 B";
    }
    const units = ["B", "KiB", "MiB", "GiB"];
    const unit = Math.min(Math.floor(Math.log(bytes) / Math.log(1024)), units.length - 1);
    const amount = bytes / (1024 ** unit);
    const formatted = new Intl.NumberFormat(undefined, {
        maximumFractionDigits: unit === 0 ? 0 : 1,
    }).format(amount);
    return formatted + " " + units[unit];
}

function parseExactJson(source, unsupportedMessage) {
    return JSON.parse(source, (key, value, context) => {
        if (!["build", "suggestedBuild"].includes(key) || typeof value !== "number") return value;
        if (context?.source) return context.source;
        if (Number.isSafeInteger(value)) return String(value);
        throw new Error(unsupportedMessage);
    });
}
