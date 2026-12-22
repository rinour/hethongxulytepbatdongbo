const el = (id) => document.getElementById(id);

let toastTimer = null;
let lastSelectedFileId = "";

function showToast(message, type = "success") {
  const toast = el("toast");
  toast.textContent = message;
  toast.className = `toast ${type}`;
  toast.style.display = "block";
  clearTimeout(toastTimer);
  toastTimer = setTimeout(() => {
    toast.style.display = "none";
  }, 3500);
}

function formatBytes(bytes) {
  if (bytes == null) return "--";
  if (bytes < 1024) return `${bytes} B`;
  if (bytes < 1024 * 1024) return `${(bytes / 1024).toFixed(1)} KB`;
  return `${(bytes / (1024 * 1024)).toFixed(2)} MB`;
}

function formatTime(iso) {
  if (!iso) return "--";
  const d = new Date(iso);
  return d.toLocaleString("vi-VN");
}

function escapeHtml(str) {
  return String(str ?? "")
    .replaceAll("&", "&amp;")
    .replaceAll("<", "&lt;")
    .replaceAll(">", "&gt;")
    .replaceAll('"', "&quot;");
}

function setPill(id, label, isUp) {
  const pill = el(id);
  pill.className = `status-pill ${isUp ? "up" : "down"}`;
  pill.innerHTML = `<span class="dot"></span><span>${escapeHtml(label)}</span>`;
}

async function refreshHealth() {
  try {
    const res = await fetch("/api/health");
    const data = await res.json();
    setPill("apiStatus", `API: ${res.ok ? "Online" : "Degraded"}`, res.ok);
    setPill("dbStatus", `DB: ${data.database ?? "Unknown"}`, data.database === "Up");
    setPill("mqStatus", `RabbitMQ: ${data.rabbitmq ?? "Unknown"}`, data.rabbitmq === "Up");
  } catch {
    setPill("apiStatus", "API: Offline", false);
    setPill("dbStatus", "DB: --", false);
    setPill("mqStatus", "RabbitMQ: --", false);
  }
}

async function refreshStats() {
  try {
    const res = await fetch("/api/stats");
    if (!res.ok) return;
    const s = await res.json();
    el("statFiles").textContent = s.totalFiles ?? 0;
    el("statPending").textContent = s.pendingJobs ?? 0;
    el("statProcessing").textContent = s.processingJobs ?? 0;
    el("statCompleted").textContent = s.completedJobs ?? 0;
    el("statFailed").textContent = s.failedJobs ?? 0;
  } catch {
    // ignore transient poll failures
  }
}

async function refreshFiles() {
  try {
    const res = await fetch("/api/files");
    if (!res.ok) return;
    const files = await res.json();

    const select = el("jobFileSelect");
    const prev = lastSelectedFileId || select.value;
    if (files.length === 0) {
      select.innerHTML = `<option value="">-- Chưa có tệp nào --</option>`;
    } else {
      select.innerHTML = files
        .map((f) => `<option value="${f.id}">${escapeHtml(f.originalFileName)} (${formatBytes(f.sizeBytes)})</option>`)
        .join("");
      if (prev && files.some((f) => f.id === prev)) {
        select.value = prev;
      }
    }

    const tbody = el("filesTableBody");
    if (files.length === 0) {
      tbody.innerHTML = `<tr><td colspan="6" class="empty">Chưa có tệp nào.</td></tr>`;
      return;
    }

    tbody.innerHTML = files
      .map(
        (f) => `
      <tr>
        <td>
          <strong>${escapeHtml(f.originalFileName)}</strong>
          ${f.description ? `<div class="muted">${escapeHtml(f.description)}</div>` : ""}
        </td>
        <td class="mono">${escapeHtml(f.contentType)}</td>
        <td>${formatBytes(f.sizeBytes)}</td>
        <td>${f.jobCount}</td>
        <td>${formatTime(f.uploadedAt)}</td>
        <td>
          <div class="action-group">
            <a class="btn btn-secondary btn-sm" href="/api/files/${f.id}/download">Tệp gốc</a>
            ${
              f.latestResultUrl
                ? `<a class="btn btn-success btn-sm" href="/api${f.latestResultUrl}">Kết quả mới nhất</a>`
                : ""
            }
          </div>
        </td>
      </tr>`
      )
      .join("");
  } catch {
    // ignore transient poll failures
  }
}

async function refreshJobs() {
  try {
    const params = new URLSearchParams();
    const status = el("filterStatus").value;
    const operation = el("filterOperation").value;
    if (status) params.set("status", status);
    if (operation) params.set("operation", operation);

    const res = await fetch(`/api/jobs${params.toString() ? "?" + params.toString() : ""}`);
    if (!res.ok) return;
    const jobs = await res.json();

    const tbody = el("jobsTableBody");
    if (jobs.length === 0) {
      tbody.innerHTML = `<tr><td colspan="8" class="empty">Chưa có job nào phù hợp.</td></tr>`;
      return;
    }

    tbody.innerHTML = jobs
      .map((j) => {
        const shortId = j.id.slice(0, 8);
        const shortCid = (j.correlationId || "").slice(0, 10);
        const canRetry = j.status === "Failed" || (j.status === "Pending" && !j.publishedToQueue);
        return `
        <tr>
          <td class="mono" title="${escapeHtml(j.id)}">${shortId}…</td>
          <td>${escapeHtml(j.originalFileName)}</td>
          <td><span class="badge badge-op">${escapeHtml(j.operation)}</span></td>
          <td>
            <span class="badge badge-${escapeHtml(j.status)}">${escapeHtml(j.status)}</span>
            ${!j.publishedToQueue && j.status === "Pending" ? `<div class="muted">Đợi RabbitMQ…</div>` : ""}
          </td>
          <td>${j.attemptCount}/${j.maxRetries}</td>
          <td class="mono" title="${escapeHtml(j.correlationId)}">${escapeHtml(shortCid)}…</td>
          <td>${formatTime(j.updatedAt)}</td>
          <td>
            <div class="action-group">
              ${
                j.status === "Completed" && j.resultUrl
                  ? `<a class="btn btn-success btn-sm" href="/api${j.resultUrl}">Tải kết quả</a>`
                  : ""
              }
              ${
                canRetry
                  ? `<button class="btn btn-warn btn-sm" type="button" onclick="retryJob('${j.id}')">Thử lại</button>`
                  : ""
              }
              <button class="btn btn-secondary btn-sm" type="button" onclick="viewJobDetail('${j.id}')">Chi tiết</button>
            </div>
          </td>
        </tr>`;
      })
      .join("");
  } catch {
    // ignore transient poll failures
  }
}

window.retryJob = async (jobId) => {
  try {
    const res = await fetch(`/api/jobs/${jobId}/retry`, { method: "POST" });
    if (!res.ok) {
      const err = await res.json();
      showToast(err.error || "Không thể thử lại job.", "error");
      return;
    }
    showToast("Đã gửi lại job vào hàng đợi RabbitMQ!");
    await refreshAll();
  } catch (err) {
    showToast(`Lỗi kết nối: ${err.message}`, "error");
  }
};

window.viewJobDetail = async (jobId) => {
  try {
    const res = await fetch(`/api/jobs/${jobId}`);
    if (!res.ok) {
      showToast("Không tìm thấy thông tin job.", "error");
      return;
    }
    const job = await res.json();
    el("modalContent").textContent = JSON.stringify(job, null, 2);
    el("detailModal").style.display = "flex";
  } catch (err) {
    showToast(`Lỗi: ${err.message}`, "error");
  }
};

function updateOperationOptions() {
  const op = el("jobOperation").value;
  el("thumbnailOptions").style.display = op === "Thumbnail" ? "grid" : "none";
  el("convertOptions").style.display = op === "Convert" ? "flex" : "none";
}

async function refreshAll() {
  await Promise.all([refreshHealth(), refreshStats(), refreshFiles(), refreshJobs()]);
}

function init() {
  const dropzone = el("dropzone");
  const fileInput = el("fileInput");

  fileInput.addEventListener("change", () => {
    const f = fileInput.files?.[0];
    el("dropzoneTitle").textContent = f
      ? `Đã chọn: ${f.name} (${formatBytes(f.size)})`
      : "Chọn tệp hoặc kéo thả vào đây";
  });

  ["dragenter", "dragover"].forEach((evt) =>
    dropzone.addEventListener(evt, (e) => {
      e.preventDefault();
      dropzone.classList.add("dragover");
    })
  );
  ["dragleave", "drop"].forEach((evt) =>
    dropzone.addEventListener(evt, (e) => {
      e.preventDefault();
      dropzone.classList.remove("dragover");
    })
  );
  dropzone.addEventListener("drop", (e) => {
    if (e.dataTransfer?.files?.length) {
      fileInput.files = e.dataTransfer.files;
      const f = fileInput.files[0];
      el("dropzoneTitle").textContent = `Đã chọn: ${f.name} (${formatBytes(f.size)})`;
    }
  });

  el("uploadForm").addEventListener("submit", async (e) => {
    e.preventDefault();
    const f = fileInput.files?.[0];
    if (!f) {
      showToast("Vui lòng chọn tệp trước khi tải lên.", "error");
      return;
    }

    const btn = el("uploadBtn");
    btn.disabled = true;
    btn.textContent = "Đang tải lên…";

    try {
      const formData = new FormData();
      formData.append("file", f);
      const desc = el("fileDescription").value.trim();
      if (desc) formData.append("description", desc);

      const res = await fetch("/api/files", { method: "POST", body: formData });
      const data = await res.json();
      if (!res.ok) {
        showToast(data.error || "Tải tệp thất bại.", "error");
        return;
      }

      lastSelectedFileId = data.id;
      el("uploadForm").reset();
      el("dropzoneTitle").textContent = "Chọn tệp hoặc kéo thả vào đây";
      showToast(`Đã tải tệp "${data.originalFileName}" thành công!`);
      await refreshAll();
    } catch (err) {
      showToast(`Lỗi tải tệp: ${err.message}`, "error");
    } finally {
      btn.disabled = false;
      btn.textContent = "Tải tệp lên";
    }
  });

  el("jobForm").addEventListener("submit", async (e) => {
    e.preventDefault();
    const fileId = el("jobFileSelect").value;
    const operation = el("jobOperation").value;
    if (!fileId) {
      showToast("Vui lòng tải lên hoặc chọn một tệp trước.", "error");
      return;
    }

    const options =
      operation === "Thumbnail"
        ? {
            width: Number(el("thumbWidth").value) || 256,
            height: Number(el("thumbHeight").value) || 256,
          }
        : operation === "Convert"
        ? { mode: el("convertMode").value }
        : null;

    const btn = el("createJobBtn");
    btn.disabled = true;

    try {
      const res = await fetch("/api/jobs", {
        method: "POST",
        headers: { "Content-Type": "application/json" },
        body: JSON.stringify({ fileId, operation, options }),
      });
      const data = await res.json();
      if (!res.ok) {
        showToast(data.error || "Tạo job thất bại.", "error");
        return;
      }

      if (data.message) {
        showToast(data.message, "error");
      } else {
        showToast(`Đã tạo job ${operation} (${data.id.slice(0, 8)}…) và đẩy vào RabbitMQ!`);
      }
      await refreshAll();
    } catch (err) {
      showToast(`Lỗi tạo job: ${err.message}`, "error");
    } finally {
      btn.disabled = false;
    }
  });

  el("jobOperation").addEventListener("change", updateOperationOptions);
  el("filterStatus").addEventListener("change", refreshJobs);
  el("filterOperation").addEventListener("change", refreshJobs);
  el("refreshBtn").addEventListener("click", refreshAll);
  el("closeModalBtn").addEventListener("click", () => (el("detailModal").style.display = "none"));
  el("detailModal").addEventListener("click", (e) => {
    if (e.target === el("detailModal")) el("detailModal").style.display = "none";
  });

  updateOperationOptions();
  refreshAll();
  setInterval(refreshAll, 2000);
}

init();
