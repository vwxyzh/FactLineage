(() => {
  "use strict";

  const elements = {
    accountLabel: document.querySelector("#account-label"),
    accessRequestDialog: document.querySelector("#access-request-dialog"),
    accessRequestError: document.querySelector("#access-request-error"),
    accessRequestForm: document.querySelector("#access-request-form"),
    accessRequestMessage: document.querySelector("#access-request-message"),
    accessRequestProjectName: document.querySelector("#access-request-project-name"),
    accessRequestRole: document.querySelector("#access-request-role"),
    authPanel: document.querySelector("#auth-panel"),
    cancelAccessRequest: document.querySelector("#cancel-access-request"),
    cancelNewProject: document.querySelector("#cancel-new-project"),
    createProject: document.querySelector("#create-project"),
    emptyState: document.querySelector("#empty-state"),
    errorMessage: document.querySelector("#error-message"),
    errorPanel: document.querySelector("#error-panel"),
    filter: document.querySelector("#project-filter"),
    newProjectButton: document.querySelector("#new-project-button"),
    newProjectDialog: document.querySelector("#new-project-dialog"),
    newProjectError: document.querySelector("#new-project-error"),
    newProjectForm: document.querySelector("#new-project-form"),
    newProjectName: document.querySelector("#new-project-name"),
    newProjectRepository: document.querySelector("#new-project-repository"),
    projectCount: document.querySelector("#project-count"),
    refreshButton: document.querySelector("#refresh-button"),
    registry: document.querySelector("#registry"),
    retryButton: document.querySelector("#retry-button"),
    rows: document.querySelector("#project-rows"),
    signInButton: document.querySelector("#sign-in-button"),
    signOutButton: document.querySelector("#sign-out-button"),
    stateDot: document.querySelector("#state-dot"),
    stateLabel: document.querySelector("#state-label"),
    submitAccessRequest: document.querySelector("#submit-access-request"),
    template: document.querySelector("#project-row-template"),
    windowOptions: document.querySelectorAll('input[name="activity-window"]')
  };

  let authClient;
  let discovery;
  let projectPendingAccessRequest;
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

  function renderProjects() {
    const filter = elements.filter.value.trim().toLocaleLowerCase();
    const visible = projects.filter((project) => project.name.toLocaleLowerCase().includes(filter));

    elements.rows.replaceChildren();
    for (const project of visible) {
      const row = elements.template.content.cloneNode(true);
      const projectLink = row.querySelector(".project-link");
      const noAccess = row.querySelector(".project-no-access");
      if (project.canOpen) {
        row.querySelector(".project-name").textContent = project.name;
        projectLink.href = `/projects/detail/?id=${encodeURIComponent(project.id)}`;
        if (project.pendingAccessRequestCount > 0) {
          const badge = row.querySelector(".pending-access-badge");
          const requestLabel = `${project.pendingAccessRequestCount} pending access ${project.pendingAccessRequestCount === 1 ? "request" : "requests"}`;
          badge.textContent = `${project.pendingAccessRequestCount} pending`;
          badge.title = requestLabel;
          badge.setAttribute("aria-label", requestLabel);
          badge.hidden = false;
        }
      }
      if (!project.hasAccess) {
        const requestButton = row.querySelector(".request-access");
        if (project.canOpen) {
          noAccess.querySelector(".project-name-plain").hidden = true;
          noAccess.prepend(projectLink);
        } else {
          projectLink.hidden = true;
          row.querySelector(".project-name-plain").textContent = project.name;
        }
        noAccess.hidden = false;
        if (project.accessRequestStatus === "pending") {
          requestButton.textContent = "Pending · Withdraw";
          requestButton.addEventListener("click", () => withdrawAccessRequest(project));
        } else {
          requestButton.textContent = project.accessRequestStatus === "rejected" ? "Request again" : "Request access";
          requestButton.addEventListener("click", () => openAccessRequestDialog(project));
        }
      }
      for (const [selector, value] of [
        [".total-memories", project.totalMemories],
        [".memories-reported", project.memoriesReported],
        [".memories-revised", project.memoriesRevised],
        [".searches", project.searches],
        [".feedback-submitted", project.feedbackSubmitted]
      ]) {
        row.querySelector(selector).textContent = project.canViewOverview ? numberFormatter.format(value) : "—";
      }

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
      return (await authClient.acquireTokenSilent({
        ...request,
        redirectUri: `${window.location.origin}/auth/redirect.html`
      })).accessToken;
    } catch (error) {
      if (error instanceof msal.InteractionRequiredAuthError || error?.errorCode === "timed_out") {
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
    const headers = { Authorization: `Bearer ${token}` };
    const [directoryResponse, activityResponse] = await Promise.all([
      fetch("/v1/projects", { headers, cache: "no-store" }),
      fetch(`/v1/projects/activity-summary?hours=${encodeURIComponent(hours)}`, { headers, cache: "no-store" })
    ]);
    if (!directoryResponse.ok) throw new Error(`Project directory failed with status ${directoryResponse.status}.`);
    if (!activityResponse.ok) throw new Error(`Project activity failed with status ${activityResponse.status}.`);
    const directory = await directoryResponse.json();
    const activity = await activityResponse.json();
    const activityByProject = new Map(activity.projects.map(summary => [summary.project.id, summary]));
    projects = directory.map((entry) => {
      const hasAccess = Boolean(entry.role);
      const canViewOverview = hasAccess || entry.isGlobalAdministrator === true;
      const summary = canViewOverview ? activityByProject.get(entry.id) : null;
      return {
        id: entry.id,
        name: entry.name,
        role: entry.role,
        isGlobalAdministrator: entry.isGlobalAdministrator,
        accessRequestId: entry.accessRequestId,
        accessRequestStatus: entry.accessRequestStatus,
        pendingAccessRequestCount: entry.role === "owner" ? Number(entry.pendingAccessRequestCount || 0) : 0,
        canOpen: entry.isGlobalAdministrator || Boolean(entry.role),
        canViewOverview,
        hasAccess,
        totalMemories: summary?.totalMemories || 0,
        memoriesReported: summary?.memoriesReported || 0,
        memoriesRevised: summary?.memoriesRevised || 0,
        searches: summary?.searches || 0,
        feedbackSubmitted: summary?.feedbackSubmitted || 0
      };
    });
    elements.newProjectButton.hidden = false;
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

  function openNewProjectDialog() {
    elements.newProjectName.value = "";
    elements.newProjectRepository.value = "";
    elements.newProjectError.hidden = true;
    elements.newProjectDialog.showModal();
    elements.newProjectName.focus();
  }

  function closeNewProjectDialog() {
    elements.newProjectDialog.close();
  }

  async function createProject() {
    setBusy(elements.createProject, true);
    elements.newProjectError.hidden = true;
    try {
      const token = await acquireAccessToken();
      if (!token) return;
      const response = await fetch("/v1/projects", {
        method: "POST",
        headers: { Authorization: `Bearer ${token}`, "Content-Type": "application/json" },
        body: JSON.stringify({
          name: elements.newProjectName.value,
          repositoryUrl: elements.newProjectRepository.value || null
        })
      });
      if (!response.ok) {
        const problem = await response.json().catch(() => null);
        throw new Error(problem?.title || `Project creation failed with status ${response.status}.`);
      }
      const project = await response.json();
      window.location.assign(`/projects/detail/?id=${encodeURIComponent(project.id)}`);
    } catch (error) {
      elements.newProjectError.textContent = error?.message || "The project could not be created.";
      elements.newProjectError.hidden = false;
    } finally {
      setBusy(elements.createProject, false);
    }
  }

  function openAccessRequestDialog(project) {
    projectPendingAccessRequest = project;
    elements.accessRequestProjectName.textContent = project.name;
    elements.accessRequestRole.value = "reader";
    elements.accessRequestMessage.value = "";
    elements.accessRequestError.hidden = true;
    elements.accessRequestDialog.showModal();
  }

  function closeAccessRequestDialog() {
    elements.accessRequestDialog.close();
    projectPendingAccessRequest = null;
  }

  async function submitAccessRequest() {
    if (!projectPendingAccessRequest) return;
    setBusy(elements.submitAccessRequest, true);
    elements.accessRequestError.hidden = true;
    try {
      const token = await acquireAccessToken();
      if (!token) return;
      const response = await fetch(`/v1/projects/${encodeURIComponent(projectPendingAccessRequest.id)}/access-requests`, {
        method: "POST",
        headers: { Authorization: `Bearer ${token}`, "Content-Type": "application/json" },
        body: JSON.stringify({ requestedRole: elements.accessRequestRole.value, message: elements.accessRequestMessage.value })
      });
      if (!response.ok) {
        const problem = await response.json().catch(() => null);
        throw new Error(problem?.title || `Access request failed with status ${response.status}.`);
      }
      closeAccessRequestDialog();
      await loadProjects();
    } catch (error) {
      elements.accessRequestError.textContent = error?.message || "Access could not be requested.";
      elements.accessRequestError.hidden = false;
    } finally {
      setBusy(elements.submitAccessRequest, false);
    }
  }

  async function withdrawAccessRequest(project) {
    if (!project.accessRequestId) return;
    try {
      const token = await acquireAccessToken();
      if (!token) return;
      const response = await fetch(`/v1/projects/${encodeURIComponent(project.id)}/access-requests/${encodeURIComponent(project.accessRequestId)}`, {
        method: "DELETE",
        headers: { Authorization: `Bearer ${token}` }
      });
      if (!response.ok) throw new Error(`Access request withdrawal failed with status ${response.status}.`);
      await loadProjects();
    } catch (error) {
      showError(error);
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
  elements.newProjectButton.addEventListener("click", openNewProjectDialog);
  elements.newProjectForm.addEventListener("submit", (event) => {
    event.preventDefault();
    createProject();
  });
  elements.cancelNewProject.addEventListener("click", closeNewProjectDialog);
  elements.accessRequestForm.addEventListener("submit", (event) => {
    event.preventDefault();
    submitAccessRequest();
  });
  elements.cancelAccessRequest.addEventListener("click", closeAccessRequestDialog);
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
