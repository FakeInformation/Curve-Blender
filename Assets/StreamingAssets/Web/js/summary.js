      document
        .querySelectorAll("[data-summary-tab]")
        .forEach((button) =>
          button.addEventListener("click", () =>
            document.getElementById(button.dataset.summaryTab + "Tab").click(),
          ),
        );
    
