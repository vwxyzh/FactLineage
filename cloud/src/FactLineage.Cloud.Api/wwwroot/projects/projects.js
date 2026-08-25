(() => {
  "use strict";

  const elements = {
    accountLabel: document.querySelector("#account-label"),
    authPanel: document.querySelector("#auth-panel"),
    cancelProjectDelete: document.querySelector("#cancel-project-delete"),
    confirmProjectDelete: document.querySelector("#confirm-project-delete"),
    deleteProjectConfirmation: document.querySelector("#delete-project-confirmation"),
    deleteProjectDialog: document.querySelector("#delete-project-dialog"),
    deleteProjectError: document.querySelector("#delete-project-error"),
    deleteProjectForm: document.querySelector("#delete-project-form"),
    deleteProjectName: document.querySelector("#delete-project-name"),
    emptyState: document.querySelector("#empty-state"),
    errorMessage: document.querySelector("#error-message"),
    errorPanel: document.querySelector("#error-panel"),
    filter: document.querySelector("#project-filter"),
    projectCount: document.querySelector("#project-count"),
    refreshButton: document.querySelector("#refresh-button"),
    registry: document.querySelector("#registry"),
    retryButton: document.querySelector("#retry-button"),
    rows: document.querySelector("#project-rows"),
    signInButton: document.querySelector("#sign-in-button"),
    signOutButton: document.querySelector("#sign-out-button"),
    stateDot: document.querySelector("#state-dot"),
    stateLabel: document.querySelector("#state-label"),
    template: document.querySelector("#project-row-template"),
    windowOptions: document.querySelectorAll('input[name="activity-window"]')
  };

  let authClient;
  let canDeleteProjects = false;
  let discovery;
  let projectPendingDeletion;
  let projects = [];
  const numberFormatter = new Intl.NumberFormat();

  function setState(label, kind) {
    elements.stateLabel.textContent = label;
    elements.stateDot.className = `state-dot${kind ? ` ${kind}` : ""}`;
  }

  function setBusy(button, busy) {
    button.disabled = busy;
    button.setAttribute("aria-busy", String(busy));
  }

  function showAuthenticated(account) {
    elements.accountLabel.textContent = account.username || account.name || "Signed in";
    elements.accountLabel.hidden = false;
    elements.refreshButton.hidden = false;
    elements.signOutButton.hidden = false;
    elements.authPanel.hidden = true;
  }

  function showUnauthenticated() {
    elements.accountLabel.hidden = true;
    elements.refreshButton.hidden = true;
    elements.signOutButton.hidden = true;
    elements.registry.hidden = true;
    elements.errorPanel.hidden = true;
    elements.authPanel.hidden = false;
    setState("Sign-in required", "");
  }

  function showError(error) {
    const message = error?.message || "The project registry could not be loaded.";
    elements.errorMessage.textContent = message;
    elements.errorPanel.hidden = false;
    elements.registry.hidden = true;
    setState("Unavailable", "error");
  }

  function validRepositoryUrl(value) {
    if (!value) return null;
    try {
      const url = new URL(value);
      return url.protocol === "https:" || url.protocol === "http:" ? url : null;
    } catch {
      return null;
    }
  }

  function formatCreatedAt(value) {
    const date = new Date(value);
    if (Number.isNaN(date.valueOf())) return { text: "Unknown", machine: "" };
    return {
      text: new Intl.DateTimeFormat(undefined, { dateStyle: "medium", timeStyle: "short" }).format(date),
      machine: date.toISOString()
    };
  }

  async function copyProjectId(button, project) {
    await navigator.clipboard.writeText(project.id);
    button.dataset.copied = "true";
    button.title = `${project.name} project ID copied`;
    button.setAttribute("aria-label", `${project.name} project ID copied`);
    window.setTimeout(() => {
      delete button.dataset.copied;
      button.title = `Copy ${project.name} project ID`;
      button.setAttribute("aria-label", `Copy ${project.name} project ID`);
    }, 1600);
  }

  function openDeleteDialog(project) {
    projectPendingDeletion = project;
    elements.deleteProjectName.textContent = project.name;
    elements.deleteProjectConfirmation.value = "";
    elements.deleteProjectError.hidden = true;
    elements.confirmProjectDelete.disabled = true;
    elements.deleteProjectDialog.showModal();
    elements.deleteProjectConfirmation.focus();
  }

  function closeDeleteDialog() {
    elements.deleteProjectDialog.close();
    projectPendingDeletion = null;
  }

  async function deleteProject() {
    if (!projectPendingDeletion || elements.deleteProjectConfirmation.value !== projectPendingDeletion.name) return;
    setBusy(elements.confirmProjectDelete, true);
    elements.deleteProjectError.hidden = true;
    try {
      const token = await acquireAccessToken();
      if (!token) return;
      const response = await fetch(`/v1/projects/${encodeURIComponent(projectPendingDeletion.id)}`, {
        method: "DELETE",
        headers: { Authorization: `Bearer ${token}` }
      });
      if (!response.ok) {
        const problem = await response.json().catch(() => null);
        throw new Error(problem?.title || `Project deletion failed with status ${response.status}.`);
      }

      const deletedProjectId = projectPendingDeletion.id;
      const pending = response.status === 202;
      closeDeleteDialog();
      projects = projects.filter((project) => project.id !== deletedProjectId);
      elements.projectCount.textContent = String(projects.length);
      renderProjects();
      setState(pending ? "Deletion queued" : "Project deleted", "ready");
    } catch (error) {
      elements.deleteProjectError.textContent = error?.message || "The project could not be deleted.";
      elements.deleteProjectError.hidden = false;
    } finally {
      setBusy(elements.confirmProjectDelete, false);
    }
  }

  function renderProjects() {
    const filter = elements.filter.value.trim().toLocaleLowerCase();
    const visible = projects.filter((project) =>
      [project.name, project.repositoryUrl, project.id]
        .filter(Boolean)
        .some((value) => String(value).toLocaleLowerCase().includes(filter)));

    elements.rows.replaceChildren();
    for (const project of visible) {
      const row = elements.template.content.cloneNode(true);
      row.querySelector(".project-name").textContent = project.name;
      const copyButton = row.querySelector(".copy-project-id");
      copyButton.title = `Copy ${project.name} project ID`;
      copyButton.setAttribute("aria-label", `Copy ${project.name} project ID`);
      copyButton.addEventListener("click", () => copyProjectId(copyButton, project).catch(showError));
      const deleteButton = row.querySelector(".delete-project");
      if (canDeleteProjects) {
        deleteButton.hidden = false;
        deleteButton.setAttribute("aria-label", `Delete ${project.name}`);
        deleteButton.addEventListener("click", () => openDeleteDialog(project));
      }
      row.querySelector(".total-memories").textContent = numberFormatter.format(project.totalMemories);
      row.querySelector(".memories-reported").textContent = numberFormatter.format(project.memoriesReported);
      row.querySelector(".memories-revised").textContent = numberFormatter.format(project.memoriesRevised);
      row.querySelector(".searches").textContent = numberFormatter.format(project.searches);
      row.querySelector(".feedback-submitted").textContent = numberFormatter.format(project.feedbackSubmitted);

      const repositoryValue = row.querySelector(".repository-value");
      const repositoryUrl = validRepositoryUrl(project.repositoryUrl);
      if (repositoryUrl) {
        const link = document.createElement("a");
        link.className = "repository-link";
        link.href = repositoryUrl.href;
        link.target = "_blank";
        link.rel = "noreferrer";
        link.textContent = project.repositoryUrl;
        repositoryValue.append(link);
      } else {
        const empty = document.createElement("span");
        empty.className = "repository-empty";
        empty.textContent = "Not provided";
        repositoryValue.append(empty);
      }

      const created = formatCreatedAt(project.createdAt);
      const time = row.querySelector(".created-at");
      time.textContent = `Created ${created.text}`;
      time.dateTime = created.machine;
      elements.rows.append(row);
    }

    elements.emptyState.hidden = visible.length !== 0;
  }

  async function acquireAccessToken() {
    const account = authClient.getActiveAccount() || authClient.getAllAccounts()[0];
    if (!account) return null;
    authClient.setActiveAccount(account);
    const request = { account, scopes: [discovery.delegatedScope] };
    try {
      return (await authClient.acquireTokenSilent(request)).accessToken;
    } catch (error) {
      if (error instanceof msal.InteractionRequiredAuthError) {
        await authClient.acquireTokenRedirect(request);
        return null;
      }
      throw error;
    }
  }

  async function loadProjects() {
    elements.errorPanel.hidden = true;
    setState("Loading", "");
    const token = await acquireAccessToken();
    if (!token) {
      showUnauthenticated();
      return;
    }

    const selectedWindow = document.querySelector('input[name="activity-window"]:checked');
    const hours = selectedWindow?.value || "168";
    const response = await fetch(`/v1/projects/activity-summary?hours=${encodeURIComponent(hours)}`, {
      headers: { Authorization: `Bearer ${token}` }
    });
    if (!response.ok) throw new Error(`Project request failed with status ${response.status}.`);

    const activity = await response.json();
    canDeleteProjects = activity.canDeleteProjects === true;
    projects = activity.projects.map((summary) => ({
      ...summary.project,
      totalMemories: summary.totalMemories,
      memoriesReported: summary.memoriesReported,
      memoriesRevised: summary.memoriesRevised,
      searches: summary.searches,
      feedbackSubmitted: summary.feedbackSubmitted
    }));
    projects.sort((left, right) => new Date(right.createdAt) - new Date(left.createdAt));
    elements.projectCount.textContent = String(projects.length);
    elements.registry.hidden = false;
    renderProjects();
    setState("Connected", "ready");
  }

  async function signIn() {
    setBusy(elements.signInButton, true);
    try {
      await authClient.loginRedirect({ scopes: [discovery.delegatedScope], prompt: "select_account" });
    } catch (error) {
      showError(error);
      setBusy(elements.signInButton, false);
    }
  }

  async function initialize() {
    try {
      discovery = await fetch("/.well-known/factlineage-mcp.json").then((response) => {
        if (!response.ok) throw new Error("Instance discovery is unavailable.");
        return response.json();
      });
      authClient = new msal.PublicClientApplication({
        auth: {
          clientId: discovery.clientId,
          authority: discovery.authority,
          redirectUri: `${window.location.origin}/projects/`,
          postLogoutRedirectUri: `${window.location.origin}/projects/`
        },
        cache: { cacheLocation: "sessionStorage" }
      });
      await authClient.initialize();
      const redirectResult = await authClient.handleRedirectPromise();
      if (redirectResult?.account) authClient.setActiveAccount(redirectResult.account);

      const account = authClient.getActiveAccount() || authClient.getAllAccounts()[0];
      if (!account) {
        showUnauthenticated();
        return;
      }
      authClient.setActiveAccount(account);
      showAuthenticated(account);
      await loadProjects();
    } catch (error) {
      showError(error);
    }
  }

  elements.filter.addEventListener("input", renderProjects);
  elements.deleteProjectConfirmation.addEventListener("input", () => {
    elements.confirmProjectDelete.disabled = elements.deleteProjectConfirmation.value !== projectPendingDeletion?.name;
  });
  elements.deleteProjectForm.addEventListener("submit", (event) => {
    event.preventDefault();
    deleteProject();
  });
  elements.cancelProjectDelete.addEventListener("click", closeDeleteDialog);
  elements.deleteProjectDialog.addEventListener("close", () => {
    projectPendingDeletion = null;
  });
  for (const option of elements.windowOptions) {
    option.addEventListener("change", () => loadProjects().catch(showError));
  }
  elements.signInButton.addEventListener("click", signIn);
  elements.retryButton.addEventListener("click", () => loadProjects().catch(showError));
  elements.refreshButton.addEventListener("click", async () => {
    setBusy(elements.refreshButton, true);
    try { await loadProjects(); } catch (error) { showError(error); }
    finally { setBusy(elements.refreshButton, false); }
  });
  elements.signOutButton.addEventListener("click", () => authClient.logoutRedirect({ account: authClient.getActiveAccount() }));

  window.addEventListener("load", initialize, { once: true });
})();
