// Runs before the page is painted, so the saved theme never flashes.
(function () {
  try {
    var theme = localStorage.getItem('documind.theme');
    if (theme === 'light' || theme === 'dark') {
      document.documentElement.dataset.theme = theme;
    }
  } catch (e) { /* storage unavailable: follow the system setting */ }
})();
