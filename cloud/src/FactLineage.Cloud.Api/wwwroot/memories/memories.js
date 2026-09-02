(() => {
  "use strict";

  const elements = {
    accountLabel: document.querySelector("#account-label"),
    authPanel: document.querySelector("#auth-panel"),
    emptyResults: document.querySelector("#empty-results"),
    errorMessage: document.querySelector("#error-message"),
    errorPanel: document.querySelector("#error-panel"),
    form: document.querySelector("#memory-search-form"),
    limit: document.querySelector("#result-limit"),
    minScore: document.querySelector("#minimum-score"),
    progress: document.querySelector("#search-progress"),
    project: document.querySelector("#project-select"),
    query: document.querySelector("#memory-query"),
    resultCount: document.querySelector("#result-count"),
    results: document.querySelector("#memory-results"),
    resultsTitle: document.querySelector("#results-title"),
    retryButton: document.querySelector("#retry-button"),
    searchButton: document.querySelector("#search-button"),
    searchWorkspace: document.querySelector("#search-workspace"),
    signInButton: document.querySelector("#sign-in-button"),
    signOutButton: document.querySelector("#sign-out-button"),
    stateDot: document.querySelector("#state-dot"),
    stateLabel: document.querySelector("#state-label"),
    template: document.querySelector("#memory-result-template"),
    type: document.querySelector("#memory-type")
  };

  let authClient;
  let discovery;

  function setState(label, kind) {
    elements.stateLabel.textContent = label;
    elements.stateDot.className = `state-dot${kind ? ` ${kind}` : ""}`;
  }

  function setBusy(busy) {
    elements.searchButton.disabled = busy;
    elements.searchButton.setAttribute("aria-busy", String(busy));
    elements.progress.hidden = !busy;
  }

  function showAuthenticated(account) {
    elements.accountLabel.textContent = account.username || account.name || "Signed in";
    elements.accountLabel.hidden = false;
    elements.signOutButton.hidden = false;
    elements.authPanel.hidden = true;
  }

  function showUnauthenticated() {
    elements.accountLabel.hidden = true;
    elements.signOutButton.hidden = true;
    elements.searchWorkspace.hidden = true;
    elements.errorPanel.hidden = true;
    elements.authPanel.hidden = false;
    setState("Sign-in required", "");
  }

  function showError(error) {
    elements.errorMessage.textContent = error?.message || "Memories could not be loaded.";
    elements.errorPanel.hidden = false;
    setState("Unavailable", "error");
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

  function formatReference(reference) {
    const symbol = reference.symbol ? ` · ${reference.symbol}` : "";
    return `${reference.path}:${reference.startLine}-${reference.endLine}${symbol}`;
  }

  function renderFeedbackSummary(item, summary) {
    const usefulCount = Number(summary?.usefulCount || 0);
    const notUsefulCount = Number(summary?.notUsefulCount || 0);
    const total = usefulCount + notUsefulCount;
    const state = item.querySelector(".feedback-state");
    state.textContent = summary?.needsReview ? "Needs review" : total ? "Community feedback" : "No feedback yet";
    state.classList.toggle("needs-review", summary?.needsReview === true);
    item.querySelector(".feedback-counts").textContent = total
      ? `${usefulCount} useful · ${notUsefulCount} not useful`
      : "";
  }

  function setFeedbackBusy(item, busy) {
    for (const control of item.querySelectorAll(".feedback-form button, .feedback-form select, .feedback-form textarea")) {
      control.disabled = busy;
    }
    item.querySelector(".feedback-submit").disabled = busy || !item.querySelector(".feedback-reason").value;
  }

  async function submitFeedback(item, memory, reason) {
    const message = item.querySelector(".feedback-message");
    message.textContent = "";
    message.classList.remove("error");
    setFeedbackBusy(item, true);
    try {
      const token = await acquireAccessToken();
      if (!token) return;
      const sentiment = reason === "useful" ? "useful" : "not_useful";
      const response = await fetch(`/v1/memories/${encodeURIComponent(memory.memoryId)}/versions/${memory.version}/feedback`, {
        method: "PUT",
        headers: { Authorization: `Bearer ${token}`, "Content-Type": "application/json" },
        body: JSON.stringify({
          sentiment,
          reason,
          comment: item.querySelector(".feedback-comment").value.trim() || null,
          searchQuery: elements.query.value.trim() || null
        })
      });
      if (!response.ok) {
        const problem = await response.json().catch(() => null);
        throw new Error(problem?.title || `Feedback failed with status ${response.status}.`);
      }
      const result = await response.json();
      renderFeedbackSummary(item, result.summary);
      item.querySelector(".feedback-reason").value = reason === "useful" ? "" : reason;
      message.textContent = "Feedback saved.";
    } catch (error) {
      message.textContent = error?.message || "Feedback could not be saved.";
      message.classList.add("error");
    } finally {
      setFeedbackBusy(item, false);
    }
  }

  async function removeFeedback(item, memory) {
    const message = item.querySelector(".feedback-message");
    message.textContent = "";
    message.classList.remove("error");
    setFeedbackBusy(item, true);
    try {
      const token = await acquireAccessToken();
      if (!token) return;
      const response = await fetch(`/v1/memories/${encodeURIComponent(memory.memoryId)}/versions/${memory.version}/feedback`, {
        method: "DELETE",
        headers: { Authorization: `Bearer ${token}` }
      });
      if (!response.ok) {
        const problem = await response.json().catch(() => null);
        throw new Error(problem?.title || `Feedback removal failed with status ${response.status}.`);
      }
      renderFeedbackSummary(item, await response.json());
      item.querySelector(".feedback-reason").value = "";
      item.querySelector(".feedback-comment").value = "";
      message.textContent = "Your feedback was removed.";
    } catch (error) {
      message.textContent = error?.message || "Feedback could not be removed.";
      message.classList.add("error");
    } finally {
      setFeedbackBusy(item, false);
    }
  }

  function renderResults(results) {
    elements.results.replaceChildren();
    for (const result of results) {
      const memory = result.memory;
      const item = elements.template.content.cloneNode(true);
      item.querySelector(".memory-type").textContent = memory.type;
      item.querySelector(".memory-version").textContent = `Version ${memory.version}`;
      item.querySelector(".memory-title").textContent = memory.title;
      item.querySelector(".memory-score").textContent = `Rank ${Number(result.rankingScore).toFixed(3)} · Source ${Number(result.score).toFixed(3)}`;
      item.querySelector(".memory-summary").textContent = memory.summary;
      item.querySelector(".memory-agent").textContent = memory.agentName || memory.createdBy || "Unknown";
      const created = item.querySelector(".memory-created");
      created.dateTime = memory.createdAt;
      created.textContent = new Intl.DateTimeFormat(undefined, { dateStyle: "medium", timeStyle: "short" }).format(new Date(memory.createdAt));
      item.querySelector(".memory-id").textContent = memory.memoryId;

      if (memory.details !== null && memory.details !== undefined) {
        const details = item.querySelector(".memory-details");
        details.hidden = false;
        details.querySelector("pre").textContent = JSON.stringify(memory.details, null, 2);
      }

      if (memory.codeReferences?.length) {
        const references = item.querySelector(".code-references");
        references.hidden = false;
        const list = references.querySelector("ul");
        for (const reference of memory.codeReferences) {
          const entry = document.createElement("li");
          entry.textContent = formatReference(reference);
          list.append(entry);
        }
      }
      const resultItem = item.querySelector(".memory-result");
      const reason = resultItem.querySelector(".feedback-reason");
      const message = resultItem.querySelector(".feedback-message");
      renderFeedbackSummary(resultItem, result.feedbackSummary || memory.feedbackSummary);
      reason.addEventListener("change", () => {
        message.textContent = "";
        message.classList.remove("error");
        resultItem.querySelector(".feedback-submit").disabled = !reason.value;
      });
      resultItem.querySelector(".feedback-useful").addEventListener("click", () => {
        message.classList.remove("error");
        submitFeedback(resultItem, memory, "useful");
      });
      resultItem.querySelector(".feedback-form").addEventListener("submit", (event) => {
        event.preventDefault();
        if (reason.value) submitFeedback(resultItem, memory, reason.value);
      });
      resultItem.querySelector(".feedback-remove").addEventListener("click", () => removeFeedback(resultItem, memory));
      elements.results.append(item);
    }

    elements.resultCount.textContent = `${results.length} result${results.length === 1 ? "" : "s"}`;
    elements.resultCount.hidden = false;
    elements.emptyResults.textContent = results.length ? "" : "No indexed memories matched this query.";
    elements.emptyResults.hidden = results.length !== 0;
  }

  async function loadProjects() {
    elements.errorPanel.hidden = true;
    setState("Loading projects", "");
    const token = await acquireAccessToken();
    if (!token) {
      showUnauthenticated();
      return;
    }

    const response = await fetch("/v1/projects", { headers: { Authorization: `Bearer ${token}` } });
    if (!response.ok) throw new Error(`Project directory failed with status ${response.status}.`);
    const projects = (await response.json())
      .filter((project) => project.role)
      .sort((left, right) => left.name.localeCompare(right.name));

    elements.project.replaceChildren();
    for (const project of projects) {
      const option = document.createElement("option");
      option.value = project.id;
      option.textContent = project.name;
      elements.project.append(option);
    }
    elements.project.disabled = projects.length === 0;
    elements.searchButton.disabled = projects.length === 0;
    elements.searchWorkspace.hidden = false;
    if (!projects.length) elements.emptyResults.textContent = "No readable projects are available for this account.";
    setState("Connected", "ready");
  }

  async function searchMemories() {
    const query = elements.query.value.trim();
    if (!query || !elements.project.value) return;
    const minScore = elements.minScore.value === "" ? null : Number(elements.minScore.value);
    elements.errorPanel.hidden = true;
    elements.emptyResults.hidden = true;
    elements.resultsTitle.textContent = `Results for “${query}”`;
    setBusy(true);
    setState("Searching", "");
    try {
      const token = await acquireAccessToken();
      if (!token) return;
      const response = await fetch(`/v1/projects/${encodeURIComponent(elements.project.value)}/search`, {
        method: "POST",
        headers: { Authorization: `Bearer ${token}`, "Content-Type": "application/json" },
        body: JSON.stringify({
          query,
          type: elements.type.value || null,
          limit: Number(elements.limit.value),
          minScore
        })
      });
      if (!response.ok) {
        const problem = await response.json().catch(() => null);
        throw new Error(problem?.title || `Memory search failed with status ${response.status}.`);
      }
      renderResults(await response.json());
      setState("Connected", "ready");
    } catch (error) {
      showError(error);
    } finally {
      setBusy(false);
    }
  }

  async function signIn() {
    elements.signInButton.disabled = true;
    try {
      const result = await authClient.loginPopup({
        scopes: [discovery.delegatedScope],
        prompt: "select_account",
        redirectUri: `${window.location.origin}/auth/redirect.html`
      });
      authClient.setActiveAccount(result.account);
      showAuthenticated(result.account);
      await loadProjects();
    } catch (error) {
      showError(error);
    } finally {
      elements.signInButton.disabled = false;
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
          redirectUri: `${window.location.origin}/auth/redirect.html`,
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

  elements.form.addEventListener("submit", (event) => {
    event.preventDefault();
    searchMemories();
  });
  elements.signInButton.addEventListener("click", signIn);
  elements.signOutButton.addEventListener("click", () => authClient.logoutRedirect({ account: authClient.getActiveAccount() }));
  elements.retryButton.addEventListener("click", () => loadProjects().catch(showError));
  window.addEventListener("load", initialize, { once: true });
})();