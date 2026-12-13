(() => {
    const STORAGE_KEY = "server-monitor-theme";

    // Apply before the dashboard renders to avoid a theme flash.
    try {
        document.documentElement.dataset.theme =
            localStorage.getItem(STORAGE_KEY) === "light" ? "light" : "dark";
    } catch {
        document.documentElement.dataset.theme = "dark";
    }

    document.addEventListener("DOMContentLoaded", () => {
        const select = document.getElementById("theme-select");
        if (!select) return;

        select.value = document.documentElement.dataset.theme;
        select.disabled = false;
        select.addEventListener("change", event => {
            const theme = event.target.value;
            document.documentElement.dataset.theme = theme;
            try {
                localStorage.setItem(STORAGE_KEY, theme);
            } catch {
                // Theme still works for this session.
            }
        });
    });
})();
