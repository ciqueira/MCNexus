(function () {
  const prefersReducedMotion = () =>
    window.matchMedia && window.matchMedia("(prefers-reduced-motion: reduce)").matches;

  function initCarousel(root) {
    const track = root.querySelector(".showcase-track");
    const dotsContainer = root.querySelector(".showcase-dots");
    if (!track || !dotsContainer) return;

    const slides = Array.from(track.querySelectorAll(".showcase-slide"));
    if (slides.length === 0) return;

    const intervalMs = Math.max(2000, parseInt(root.getAttribute("data-interval") || "6000", 10) || 6000);
    let current = 0;
    let timer = null;
    let isPaused = false;
    let touchStartX = null;

    dotsContainer.innerHTML = "";
    const dots = slides.map((slide, index) => {
      const caption = slide.querySelector("figcaption");
      const label = caption ? caption.textContent.trim() : `Slide ${index + 1}`;
      const button = document.createElement("button");
      button.type = "button";
      button.className = "showcase-dot";
      button.setAttribute("role", "tab");
      button.setAttribute("aria-label", label);
      button.setAttribute("aria-selected", index === 0 ? "true" : "false");
      button.addEventListener("click", () => {
        goTo(index);
        restartTimer();
      });
      dotsContainer.appendChild(button);
      return button;
    });

    function goTo(index) {
      current = ((index % slides.length) + slides.length) % slides.length;
      track.style.transform = `translateX(-${current * 100}%)`;
      slides.forEach((slide, i) => {
        const active = i === current;
        slide.classList.toggle("is-active", active);
        slide.setAttribute("aria-hidden", active ? "false" : "true");
      });
      dots.forEach((dot, i) => {
        const active = i === current;
        dot.classList.toggle("is-active", active);
        dot.setAttribute("aria-selected", active ? "true" : "false");
      });
    }

    function stopTimer() {
      if (timer !== null) {
        window.clearInterval(timer);
        timer = null;
      }
    }

    function startTimer() {
      if (slides.length <= 1 || isPaused || document.hidden || prefersReducedMotion()) return;
      stopTimer();
      timer = window.setInterval(() => {
        goTo(current + 1);
      }, intervalMs);
    }

    function restartTimer() {
      stopTimer();
      startTimer();
    }

    if (slides.length <= 1) {
      dotsContainer.hidden = true;
    }

    root.addEventListener("mouseenter", () => {
      isPaused = true;
      stopTimer();
    });
    root.addEventListener("mouseleave", () => {
      isPaused = false;
      startTimer();
    });
    root.addEventListener("focusin", () => {
      isPaused = true;
      stopTimer();
    });
    root.addEventListener("focusout", (event) => {
      if (!root.contains(event.relatedTarget)) {
        isPaused = false;
        startTimer();
      }
    });

    root.addEventListener("keydown", (event) => {
      if (event.key === "ArrowRight") {
        event.preventDefault();
        goTo(current + 1);
        restartTimer();
      } else if (event.key === "ArrowLeft") {
        event.preventDefault();
        goTo(current - 1);
        restartTimer();
      }
    });

    root.addEventListener(
      "touchstart",
      (event) => {
        if (event.touches.length === 1) {
          touchStartX = event.touches[0].clientX;
        }
      },
      { passive: true }
    );

    root.addEventListener(
      "touchend",
      (event) => {
        if (touchStartX === null || event.changedTouches.length === 0) return;
        const deltaX = event.changedTouches[0].clientX - touchStartX;
        touchStartX = null;
        if (Math.abs(deltaX) > 40) {
          goTo(deltaX < 0 ? current + 1 : current - 1);
          restartTimer();
        }
      },
      { passive: true }
    );

    document.addEventListener("visibilitychange", () => {
      if (document.hidden) {
        stopTimer();
      } else {
        startTimer();
      }
    });

    goTo(0);
    startTimer();
  }

  document.addEventListener("DOMContentLoaded", () => {
    document.querySelectorAll("[data-carousel]").forEach(initCarousel);
  });
})();
