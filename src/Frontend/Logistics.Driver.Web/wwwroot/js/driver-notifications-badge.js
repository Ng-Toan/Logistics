(function (root) {
    "use strict";

    function createBadgeCoordinator(fetchCount, onCountChanged) {
        let lifecycleEpoch = 0;
        let requestSequence = 0;
        let mutationGeneration = 0;
        let running = false;
        let unreadCount = 0;

        function start() {
            stop();
            lifecycleEpoch += 1;
            running = true;
            return pollOnce();
        }

        function stop() {
            running = false;
            lifecycleEpoch += 1;
        }

        async function pollOnce() {
            if (!running) {
                return null;
            }

            const epoch = lifecycleEpoch;
            const seq = ++requestSequence;
            const mutGen = mutationGeneration;

            try {
                const payload = await fetchCount();
                if (!running || epoch !== lifecycleEpoch || seq !== requestSequence || mutGen !== mutationGeneration) {
                    return null;
                }

                if (payload && typeof payload.unreadCount === "number" && payload.unreadCount >= 0) {
                    unreadCount = payload.unreadCount;
                    onCountChanged(unreadCount);
                    return unreadCount;
                }
            } catch (_) {
                // Keep existing badge count on transient poll errors.
            }

            return null;
        }

        function notifyMutationCompleted(nextCount) {
            mutationGeneration += 1;
            if (typeof nextCount === "number" && nextCount >= 0) {
                unreadCount = nextCount;
                onCountChanged(unreadCount);
            }
        }

        return {
            start,
            stop,
            pollOnce,
            notifyMutationCompleted,
            getUnreadCount: function () { return unreadCount; }
        };
    }

    function applyBadgeDom(badgeElement, count) {
        if (!badgeElement) {
            return;
        }

        if (count > 0) {
            badgeElement.textContent = String(count);
            badgeElement.classList.remove("d-none");
        } else {
            badgeElement.textContent = "0";
            badgeElement.classList.add("d-none");
        }
    }

    const exported = {
        createBadgeCoordinator,
        applyBadgeDom
    };

    if (typeof module !== "undefined" && module.exports) {
        module.exports = exported;
    } else {
        root.LogisticsDriverNotificationsBadge = exported;

        if (typeof document !== "undefined") {
            const badgeEl = document.getElementById("driverNotificationBadge");
            const bottomBadgeEl = document.getElementById("driverBottomNotificationBadge");
            const menuDotEl = document.getElementById("driverMenuNotificationDot");
            if (badgeEl || bottomBadgeEl || menuDotEl) {
                const coordinator = createBadgeCoordinator(async function () {
                    const response = await fetch("/driver-data/notifications/unread-count", {
                        credentials: "same-origin",
                        cache: "no-store"
                    });
                    if (!response.ok) {
                        return null;
                    }

                    return response.json();
                }, function (count) {
                    applyBadgeDom(badgeEl, count);
                    applyBadgeDom(bottomBadgeEl, count);
                    if (menuDotEl) {
                        if (count > 0) {
                            menuDotEl.classList.remove("d-none");
                        } else {
                            menuDotEl.classList.add("d-none");
                        }
                    }
                });

                root.driverNotificationBadgeCoordinator = coordinator;
                coordinator.start();

                const timer = setInterval(function () {
                    if (document.visibilityState === "visible") {
                        coordinator.pollOnce();
                    }
                }, 60000);

                window.addEventListener("pagehide", function () {
                    clearInterval(timer);
                    coordinator.stop();
                });
            }
        }
    }
})(typeof window !== "undefined" ? window : globalThis);
