(function () {
    function initDeleteAccountCountdown() {
        const btn = document.getElementById('delete-btn');
        const countdownSpan = document.getElementById('countdown');
        const btnText = document.getElementById('btn-text');
        if (!btn || !countdownSpan || !btnText) {
            return;
        }

        let timeLeft = 10;
        const timer = setInterval(function () {
            timeLeft--;
            if (timeLeft <= 0) {
                clearInterval(timer);
                btn.removeAttribute('disabled');
                countdownSpan.parentElement.innerHTML = btnText.innerHTML;
            } else {
                countdownSpan.textContent = String(timeLeft);
            }
        }, 1000);
    }

    if (document.readyState === 'loading') {
        document.addEventListener('DOMContentLoaded', initDeleteAccountCountdown);
    } else {
        initDeleteAccountCountdown();
    }
})();
