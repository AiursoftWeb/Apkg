(() => {
    if (window.__aiursoftConfirmBound) {
        return;
    }
    window.__aiursoftConfirmBound = true;

    const confirmedSubmitters = new WeakSet();

    document.addEventListener('click', event => {
        if (event.defaultPrevented) {
            return;
        }

        const target = event.target;
        if (!(target instanceof Element)) {
            return;
        }

        const trigger = target.closest('[data-confirm]');
        if (!trigger || trigger instanceof HTMLFormElement || trigger.matches(':disabled')) {
            return;
        }

        const message = trigger.getAttribute('data-confirm');
        if (!message) {
            return;
        }

        if (!window.confirm(message)) {
            event.preventDefault();
            event.stopImmediatePropagation();
            return;
        }

        confirmedSubmitters.add(trigger);
        setTimeout(() => confirmedSubmitters.delete(trigger), 0);
    }, true);

    document.addEventListener('submit', event => {
        if (event.defaultPrevented) {
            return;
        }

        const form = event.target;
        if (!(form instanceof HTMLFormElement)) {
            return;
        }

        const submitter = event.submitter instanceof Element
            ? event.submitter.closest('[data-confirm]')
            : null;

        if (submitter && submitter !== form) {
            if (confirmedSubmitters.has(submitter)) {
                confirmedSubmitters.delete(submitter);
                return;
            }

            const submitterMessage = submitter.getAttribute('data-confirm');
            if (submitterMessage && !window.confirm(submitterMessage)) {
                event.preventDefault();
                event.stopImmediatePropagation();
            }
            return;
        }

        const formMessage = form.getAttribute('data-confirm');
        if (!formMessage) {
            return;
        }

        if (!window.confirm(formMessage)) {
            event.preventDefault();
            event.stopImmediatePropagation();
        }
    }, true);
})();
