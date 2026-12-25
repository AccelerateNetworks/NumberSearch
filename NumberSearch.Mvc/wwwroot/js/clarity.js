// Microsoft Clarity loader. _Clarity.cshtml only adds this file to pages that may be recorded, see ClarityPages.cs.
(function (w, d) {
    'use strict';
    try {
        const project = d.currentScript.dataset.project;
        if (!/^[a-z0-9]{6,20}$/.test(project || '') || w.clarity) { return; }

        // Clarity stores the full address. Ad and campaign tags are fine, anything else in the query means no recording.
        const clickIds = ['gclid', 'gbraid', 'wbraid', 'gad_source', 'gad_campaignid', 'fbclid', 'msclkid', 'li_fat_id'];
        for (const [name, value] of new URLSearchParams(w.location.search)) {
            const campaign = /^utm_(source|medium|campaign|term|content|id)$/.test(name) && /^[\w .|+-]{0,100}$/.test(value) && !/\d{7}/.test(value);
            if (!campaign && !clickIds.includes(name)) { return; }
        }

        // The page someone came from can hold an order id in its path, so Clarity only gets the site name.
        if (d.referrer) {
            const site = new URL(d.referrer).origin + '/';
            Object.defineProperty(d, 'referrer', { configurable: true, get: () => site });
            if (d.referrer !== site) { return; }
        }

        // Mask all text and input on the page, whatever the project settings say.
        d.documentElement.setAttribute('data-clarity-mask', 'true');

        // Clarity's own "start" call carries the project settings. Tighten them here as well. These names come from
        // Clarity's source, not its documentation. If they change, the mask above still applies.
        const clarity = w.clarity = function (method, config) {
            if (method === 'start' && config) {
                config.content = false;
                config.fraud = false;
                config.unmask = [];
                config.drop = (config.drop || []).concat(clickIds);
            }
            (clarity.q = clarity.q || []).push(arguments);
        };

        // No cookies.
        w.clarity('consentv2', { ad_Storage: 'denied', analytics_Storage: 'denied' });

        const load = function () {
            const script = d.createElement('script');
            script.async = true;
            script.src = 'https://www.clarity.ms/tag/' + project;
            d.head.appendChild(script);
        };

        // The layout lets browsers prepare pages early. Only count a page once it is really shown.
        if (d.prerendering) { d.addEventListener('prerenderingchange', load, { once: true }); }
        else { load(); }
    } catch { /* no recording */ }
})(window, document);
