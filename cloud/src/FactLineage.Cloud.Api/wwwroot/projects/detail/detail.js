(() => {
  "use strict";

  const elements = {
    accountLabel: document.querySelector("#account-label"),
    accessRequestList: document.querySelector("#access-request-list"),
    accessRequestManagement: document.querySelector("#access-request-management"),
    accessReviewError: document.querySelector("#access-review-error"),
    addAdministrator: document.querySelector("#add-administrator"),
    addAdministratorForm: document.querySelector("#add-administrator-form"),
    administratorActorId: document.querySelector("#administrator-actor-id"),
    administratorCandidates: document.querySelector("#administrator-candidates"),
    administratorError: document.querySelector("#administrator-error"),
    administratorList: document.querySelector("#administrator-list"),
    authPanel: document.querySelector("#auth-panel"),
    cancelProjectDelete: document.querySelector("#cancel-project-delete"),
    confirmProjectDelete: document.querySelector("#confirm-project-delete"),
    copyProjectId: document.querySelector("#copy-project-id"),
    createdAt: document.querySelector("#created-at"),
    dangerZone: document.querySelector("#danger-zone"),
    deleteProject: document.querySelector("#delete-project"),
    deleteProjectConfirmation: document.querySelector("#delete-project-confirmation"),
    deleteProjectDialog: document.querySelector("#delete-project-dialog"),
    deleteProjectError: document.querySelector("#delete-project-error"),
    deleteProjectForm: document.querySelector("#delete-project-form"),
    deleteProjectName: document.querySelector("#delete-project-name"),
    errorMessage: document.querySelector("#error-message"),
    errorPanel: document.querySelector("#error-panel"),
    memberError: document.querySelector("#member-error"),
    memberList: document.querySelector("#member-list"),
    memberManagement: document.querySelector("#member-management"),
    pageTitle: document.querySelector("#page-title"),
    projectDetail: document.querySelector("#project-detail"),
    projectId: document.querySelector("#project-id"),
    refreshButton: document.querySelector("#refresh-button"),
    repositoryValue: document.querySelector("#repository-value"),
    retryButton: document.querySelector("#retry-button"),
    signInButton: document.querySelector("#sign-in-button"),
    signOutButton: document.querySelector("#sign-out-button"),
    stateDot: document.querySelector("#state-dot"),
    stateLabel: document.querySelector("#state-label")
  };

  let authClient;
  let canAddAdministrators = false;
  let canManageAdministrators = false;
  let hasProjectAccess = false;
  let canViewProjectOverview = false;
  let discovery;
  let project;
  let canDeleteProjects = false;
  let candidateSearchController;
  let candidateSearchTimer;
  const projectId = new URLSearchParams(window.location.search).get("id");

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
    elements.projectDetail.hidden = true;
    elements.errorPanel.hidden = true;
    elements.authPanel.hidden = false;
    setState("Sign-in required", "");
  }

  function showError(error) {
    elements.errorMessage.textContent = error?.message || "The project could not be loaded.";
    elements.errorPanel.hidden = false;
    elements.projectDetail.hidden = true;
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

  function actorLabel(actorId) {
    const subjectId = actorId.includes(":") ? actorId.slice(actorId.lastIndexOf(":") + 1) : actorId;
    return subjectId.length > 15 ? `${subjectId.slice(0, 8)}…${subjectId.slice(-5)}` : subjectId;
  }

  async function copyValue(button, value, copiedLabel) {
    await navigator.clipboard.writeText(value);
    button.dataset.copied = "true";
    button.setAttribute("aria-label", copiedLabel);
    window.setTimeout(() => {
      delete button.dataset.copied;
      button.setAttribute("aria-label", button.dataset.defaultLabel);
    }, 1600);
  }

  async function removeAdministrator(administrator) {
    elements.administratorError.hidden = true;
    try {
      const token = await acquireAccessToken();
      if (!token) return;
      const response = await fetch(`/v1/projects/${encodeURIComponent(project.id)}/administrators?actorId=${encodeURIComponent(administrator.actorId)}`, {
        method: "DELETE",
        headers: { Authorization: `Bearer ${token}` }
      });
      if (!response.ok) {
        const problem = await response.json().catch(() => null);
        throw new Error(problem?.title || `Administrator removal failed with status ${response.status}.`);
      }
      await loadProject();
    } catch (error) {
      elements.administratorError.textContent = error?.message || "The administrator could not be removed.";
      elements.administratorError.hidden = false;
    }
  }

  function renderAdministrators(administrators) {
    elements.administratorList.replaceChildren();
    if (!administrators.length) {
      const empty = document.createElement("p");
      empty.className = "empty-detail";
      empty.textContent = "No project administrators are registered.";
      elements.administratorList.append(empty);
      return;
    }

    const projectOwnerCount = administrators.filter(administrator => administrator.isProjectOwner).length;
    for (const administrator of administrators) {
      const item = document.createElement("div");
      item.className = "administrator-row";
      const identity = document.createElement("div");
      const name = document.createElement("strong");
      name.textContent = administrator.displayName || actorLabel(administrator.actorId);
      const actorId = document.createElement("code");
      actorId.textContent = administrator.actorId;
      const badges = document.createElement("span");
      badges.className = "administrator-badges";
      if (administrator.isProjectOwner) {
        const ownerBadge = document.createElement("span");
        ownerBadge.textContent = "Project";
        badges.append(ownerBadge);
      }
      if (administrator.isGlobalAdministrator) {
        const globalBadge = document.createElement("span");
        globalBadge.textContent = "Global";
        badges.append(globalBadge);
      }
      identity.append(name, badges, actorId);

      const actions = document.createElement("div");
      actions.className = "administrator-actions";
      const copy = document.createElement("button");
      copy.className = "icon-copy";
      copy.type = "button";
      copy.dataset.defaultLabel = `Copy ${name.textContent} actor ID`;
      copy.setAttribute("aria-label", copy.dataset.defaultLabel);
      copy.title = copy.dataset.defaultLabel;
      const icon = document.createElement("span");
      icon.setAttribute("aria-hidden", "true");
      copy.append(icon);
      copy.addEventListener("click", () => copyValue(copy, administrator.actorId, `${name.textContent} actor ID copied`).catch(showError));
      actions.append(copy);
      if (canManageAdministrators && administrator.isProjectOwner) {
        const remove = document.createElement("button");
        remove.className = "button remove-administrator";
        remove.type = "button";
        remove.textContent = "Remove";
        remove.disabled = projectOwnerCount <= 2;
        remove.title = remove.disabled
          ? "At least two project administrators are required."
          : `Remove ${name.textContent}`;
        remove.addEventListener("click", () => removeAdministrator(administrator));
        actions.append(remove);
      }
      item.append(identity, actions);
      elements.administratorList.append(item);
    }
  }

  async function setMemberRole(member, role) {
    elements.memberError.hidden = true;
    try {
      const token = await acquireAccessToken();
      if (!token) return;
      const response = await fetch(`/v1/projects/${encodeURIComponent(project.id)}/members/${encodeURIComponent(member.actorId)}`, {
        method: "PUT",
        headers: { Authorization: `Bearer ${token}`, "Content-Type": "application/json" },
        body: JSON.stringify({ role })
      });
      if (!response.ok) {
        const problem = await response.json().catch(() => null);
        throw new Error(problem?.title || `Role update failed with status ${response.status}.`);
      }
      await loadProject();
    } catch (error) {
      elements.memberError.textContent = error?.message || "The member role could not be updated.";
      elements.memberError.hidden = false;
    }
  }

  async function removeMember(member) {
    elements.memberError.hidden = true;
    try {
      const token = await acquireAccessToken();
      if (!token) return;
      const response = await fetch(`/v1/projects/${encodeURIComponent(project.id)}/members/${encodeURIComponent(member.actorId)}`, {
        method: "DELETE",
        headers: { Authorization: `Bearer ${token}` }
      });
      if (!response.ok) {
        const problem = await response.json().catch(() => null);
        throw new Error(problem?.title || `Member removal failed with status ${response.status}.`);
      }
      await loadProject();
    } catch (error) {
      elements.memberError.textContent = error?.message || "The member could not be removed.";
      elements.memberError.hidden = false;
    }
  }

  function renderMembers(members) {
    elements.memberList.replaceChildren();
    if (!members.length) {
      const empty = document.createElement("p");
      empty.className = "empty-detail";
      empty.textContent = "No explicit project members.";
      elements.memberList.append(empty);
      return;
    }
    const ownerCount = members.filter(member => member.role === "owner").length;
    for (const member of members) {
      const row = document.createElement("div");
      row.className = "member-row";
      const identity = document.createElement("div");
      const name = document.createElement("strong");
      name.textContent = member.displayName || actorLabel(member.actorId);
      const actorId = document.createElement("code");
      actorId.textContent = member.actorId;
      identity.append(name, actorId);
      const actions = document.createElement("div");
      actions.className = "member-actions";
      const role = document.createElement("select");
      role.setAttribute("aria-label", `Role for ${name.textContent}`);
      for (const value of ["reader", "editor", "owner"]) {
        const option = document.createElement("option");
        option.value = value;
        option.textContent = value === "owner" ? "Project admin" : value[0].toUpperCase() + value.slice(1);
        option.selected = member.role === value;
        option.disabled = member.role === "owner" && ownerCount <= 2 && value !== "owner";
        role.append(option);
      }
      if (member.role === "owner" && ownerCount <= 2) role.title = "Add a third project administrator before demoting one.";
      role.addEventListener("change", () => setMemberRole(member, role.value));
      const remove = document.createElement("button");
      remove.className = "button remove-member";
      remove.type = "button";
      remove.textContent = "Remove";
      remove.disabled = member.role === "owner" && ownerCount <= 2;
      remove.addEventListener("click", () => removeMember(member));
      actions.append(role, remove);
      row.append(identity, actions);
      elements.memberList.append(row);
    }
  }

  async function reviewAccessRequest(request, decision, role = null) {
    elements.accessReviewError.hidden = true;
    try {
      const token = await acquireAccessToken();
      if (!token) return;
      const response = await fetch(`/v1/projects/${encodeURIComponent(project.id)}/access-requests/${encodeURIComponent(request.id)}`, {
        method: "PUT",
        headers: { Authorization: `Bearer ${token}`, "Content-Type": "application/json" },
        body: JSON.stringify({ decision, role })
      });
      if (!response.ok) {
        const problem = await response.json().catch(() => null);
        throw new Error(problem?.title || `Request review failed with status ${response.status}.`);
      }
      await loadProject();
    } catch (error) {
      elements.accessReviewError.textContent = error?.message || "The access request could not be reviewed.";
      elements.accessReviewError.hidden = false;
    }
  }

  function renderAccessRequests(requests) {
    elements.accessRequestList.replaceChildren();
    if (!requests.length) {
      const empty = document.createElement("p");
      empty.className = "empty-detail";
      empty.textContent = "No pending access requests.";
      elements.accessRequestList.append(empty);
      return;
    }
    for (const request of requests) {
      const row = document.createElement("div");
      row.className = "access-request-row";
      const identity = document.createElement("div");
      const name = document.createElement("strong");
      name.textContent = request.displayName || actorLabel(request.actorId);
      const detail = document.createElement("p");
      detail.textContent = `${request.requestedRole} · ${request.message || "No message"}`;
      identity.append(name, detail);
      const actions = document.createElement("div");
      actions.className = "request-actions";
      for (const role of ["reader", "editor"]) {
        const approve = document.createElement("button");
        approve.className = "button";
        approve.type = "button";
        approve.textContent = `Approve ${role}`;
        approve.addEventListener("click", () => reviewAccessRequest(request, "approved", role));
        actions.append(approve);
      }
      const reject = document.createElement("button");
      reject.className = "button reject-request";
      reject.type = "button";
      reject.textContent = "Reject";
      reject.addEventListener("click", () => reviewAccessRequest(request, "rejected"));
      actions.append(reject);
      row.append(identity, actions);
      elements.accessRequestList.append(row);
    }
  }

  function clearCandidates() {
    elements.administratorCandidates.replaceChildren();
    elements.administratorCandidates.hidden = true;
  }

  function renderCandidates(candidates) {
    elements.administratorCandidates.replaceChildren();
    if (!candidates.length) {
      clearCandidates();
      return;
    }

    for (const candidate of candidates) {
      const row = document.createElement("div");
      row.className = "candidate-row";
      const identity = document.createElement("div");
      const name = document.createElement("strong");
      name.textContent = candidate.displayName;
      const actorId = document.createElement("code");
      actorId.textContent = candidate.actorId;
      identity.append(name, actorId);
      const add = document.createElement("button");
      add.className = "button candidate-add";
      add.type = "button";
      add.textContent = "Add";
      add.setAttribute("aria-label", `Add ${candidate.displayName} as project administrator`);
      add.addEventListener("click", () => addAdministrator(candidate.actorId));
      row.append(identity, add);
      elements.administratorCandidates.append(row);
    }
    elements.administratorCandidates.hidden = false;
  }

  async function searchAdministratorCandidates() {
    const query = elements.administratorActorId.value.trim();
    if (query.length < 2) {
      clearCandidates();
      return;
    }

    candidateSearchController?.abort();
    candidateSearchController = new AbortController();
    try {
      const token = await acquireAccessToken();
      if (!token) return;
      const response = await fetch(`/v1/projects/${encodeURIComponent(project.id)}/administrator-candidates?query=${encodeURIComponent(query)}`, {
        headers: { Authorization: `Bearer ${token}` },
        signal: candidateSearchController.signal
      });
      if (!response.ok) throw new Error(`Administrator search failed with status ${response.status}.`);
      renderCandidates(await response.json());
    } catch (error) {
      if (error?.name !== "AbortError") {
        elements.administratorError.textContent = error?.message || "Administrators could not be searched.";
        elements.administratorError.hidden = false;
      }
    }
  }

  function renderProject(summary) {
    project = { ...summary.project, administrators: summary.administrators || [] };
    document.title = `${project.name} | FactLineage`;
    elements.pageTitle.textContent = project.name;
    elements.projectId.textContent = project.id;

    const repositoryUrl = validRepositoryUrl(project.repositoryUrl);
    elements.repositoryValue.replaceChildren();
    if (repositoryUrl) {
      const link = document.createElement("a");
      link.href = repositoryUrl.href;
      link.target = "_blank";
      link.rel = "noreferrer";
      link.textContent = project.repositoryUrl;
      elements.repositoryValue.append(link);
    } else {
      elements.repositoryValue.textContent = "Not provided";
    }

    const createdAt = new Date(project.createdAt);
    elements.createdAt.textContent = Number.isNaN(createdAt.valueOf())
      ? "Unknown"
      : new Intl.DateTimeFormat(undefined, { dateStyle: "long", timeStyle: "short" }).format(createdAt);
    elements.createdAt.dateTime = Number.isNaN(createdAt.valueOf()) ? "" : createdAt.toISOString();
    if (canViewProjectOverview) renderAdministrators(project.administrators);
    else elements.administratorList.replaceChildren();
    elements.administratorList.hidden = !canViewProjectOverview;
    elements.addAdministratorForm.hidden = !canAddAdministrators;
    elements.dangerZone.hidden = !canDeleteProjects;
    elements.projectDetail.hidden = false;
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

  async function loadProject() {
    if (!projectId) throw new Error("A project ID is required.");
    elements.errorPanel.hidden = true;
    setState("Loading", "");
    const token = await acquireAccessToken();
    if (!token) {
      showUnauthenticated();
      return;
    }

    const headers = { Authorization: `Bearer ${token}` };
    const [directoryResponse, activityResponse] = await Promise.all([
      fetch("/v1/projects", { headers, cache: "no-store" }),
      fetch("/v1/projects/activity-summary?hours=24", { headers, cache: "no-store" })
    ]);
    if (!directoryResponse.ok || !activityResponse.ok) throw new Error("Project data could not be loaded.");
    const directoryEntry = (await directoryResponse.json()).find((candidate) => candidate.id === projectId);
    const activity = await activityResponse.json();
    hasProjectAccess = Boolean(directoryEntry?.role);
    canViewProjectOverview = hasProjectAccess || directoryEntry?.isGlobalAdministrator === true;
    let summary = canViewProjectOverview
      ? activity.projects.find((candidate) => candidate.project.id === projectId)
      : null;
    if (!summary && directoryEntry?.isGlobalAdministrator) {
      summary = {
        project: { id: directoryEntry.id, name: directoryEntry.name, repositoryUrl: null, createdAt: "" },
        administrators: [],
        canManageAdministrators: false,
        canDeleteProject: false
      };
    }
    if (!summary) throw new Error("The requested project was not found.");
    canDeleteProjects = summary.canDeleteProject === true;
    canManageAdministrators = summary.canManageAdministrators === true;
    canAddAdministrators = canManageAdministrators || directoryEntry?.isGlobalAdministrator === true;
    if (canManageAdministrators) {
      const [membersResponse, requestsResponse] = await Promise.all([
        fetch(`/v1/projects/${encodeURIComponent(projectId)}/members`, { headers: { Authorization: `Bearer ${token}` } }),
        fetch(`/v1/projects/${encodeURIComponent(projectId)}/access-requests?status=pending`, { headers: { Authorization: `Bearer ${token}` } })
      ]);
      if (!membersResponse.ok || !requestsResponse.ok) throw new Error("Project governance data could not be loaded.");
      renderMembers(await membersResponse.json());
      renderAccessRequests(await requestsResponse.json());
      elements.memberManagement.hidden = false;
      elements.accessRequestManagement.hidden = false;
    } else {
      elements.memberManagement.hidden = true;
      elements.accessRequestManagement.hidden = true;
    }
    renderProject(summary);
    setState("Connected", "ready");
  }

  function openDeleteDialog() {
    elements.deleteProjectName.textContent = project.name;
    elements.deleteProjectConfirmation.value = "";
    elements.deleteProjectError.hidden = true;
    elements.confirmProjectDelete.disabled = true;
    elements.deleteProjectDialog.showModal();
    elements.deleteProjectConfirmation.focus();
  }

  function closeDeleteDialog() {
    elements.deleteProjectDialog.close();
  }

  async function deleteProject() {
    if (elements.deleteProjectConfirmation.value !== project.name) return;
    setBusy(elements.confirmProjectDelete, true);
    elements.deleteProjectError.hidden = true;
    try {
      const token = await acquireAccessToken();
      if (!token) return;
      const response = await fetch(`/v1/projects/${encodeURIComponent(project.id)}`, {
        method: "DELETE",
        headers: { Authorization: `Bearer ${token}` }
      });
      if (!response.ok) {
        const problem = await response.json().catch(() => null);
        throw new Error(problem?.title || `Project deletion failed with status ${response.status}.`);
      }
      window.location.assign("/projects/");
    } catch (error) {
      elements.deleteProjectError.textContent = error?.message || "The project could not be deleted.";
      elements.deleteProjectError.hidden = false;
    } finally {
      setBusy(elements.confirmProjectDelete, false);
    }
  }

  async function addAdministrator(actorId = elements.administratorActorId.value) {
    setBusy(elements.addAdministrator, true);
    elements.administratorError.hidden = true;
    try {
      const token = await acquireAccessToken();
      if (!token) return;
      const response = await fetch(`/v1/projects/${encodeURIComponent(project.id)}/administrators`, {
        method: "POST",
        headers: { Authorization: `Bearer ${token}`, "Content-Type": "application/json" },
        body: JSON.stringify({ actorId })
      });
      if (!response.ok) {
        const problem = await response.json().catch(() => null);
        throw new Error(problem?.title || `Administrator addition failed with status ${response.status}.`);
      }
      elements.administratorActorId.value = "";
      elements.addAdministrator.disabled = true;
      clearCandidates();
      await loadProject();
    } catch (error) {
      elements.administratorError.textContent = error?.message || "The administrator could not be added.";
      elements.administratorError.hidden = false;
    } finally {
      setBusy(elements.addAdministrator, false);
    }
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
      await loadProject();
    } catch (error) {
      showError(error);
    }
  }

  elements.copyProjectId.dataset.defaultLabel = "Copy project ID";
  elements.administratorActorId.addEventListener("input", () => {
    const query = elements.administratorActorId.value.trim();
    elements.addAdministrator.disabled = !query.includes(":");
    clearTimeout(candidateSearchTimer);
    candidateSearchTimer = window.setTimeout(searchAdministratorCandidates, 250);
  });
  elements.addAdministratorForm.addEventListener("submit", (event) => {
    event.preventDefault();
    addAdministrator();
  });
  elements.copyProjectId.addEventListener("click", () => copyValue(elements.copyProjectId, project.id, "Project ID copied").catch(showError));
  elements.deleteProject.addEventListener("click", openDeleteDialog);
  elements.deleteProjectConfirmation.addEventListener("input", () => {
    elements.confirmProjectDelete.disabled = elements.deleteProjectConfirmation.value !== project?.name;
  });
  elements.deleteProjectForm.addEventListener("submit", (event) => {
    event.preventDefault();
    deleteProject();
  });
  elements.cancelProjectDelete.addEventListener("click", closeDeleteDialog);
  elements.signInButton.addEventListener("click", signIn);
  elements.retryButton.addEventListener("click", () => loadProject().catch(showError));
  elements.refreshButton.addEventListener("click", async () => {
    setBusy(elements.refreshButton, true);
    try { await loadProject(); } catch (error) { showError(error); }
    finally { setBusy(elements.refreshButton, false); }
  });
  elements.signOutButton.addEventListener("click", () => authClient.logoutRedirect({ account: authClient.getActiveAccount() }));
  window.addEventListener("load", initialize, { once: true });
})();
