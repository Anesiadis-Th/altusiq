"use client";

import { useEffect, useState, type RefObject } from "react";

export type Panel = "search" | "history" | "events" | "analytics";

interface UseActivePanelOptions {
  panelRef: RefObject<HTMLElement | null>;
  topBarRef: RefObject<HTMLElement | null>;
}

export function useActivePanel({
  panelRef,
  topBarRef,
}: UseActivePanelOptions) {
  const [activePanel, setActivePanel] = useState<Panel | null>(null);

  function toggle(panel: Panel) {
    setActivePanel((current) => (current === panel ? null : panel));
  }

  function close() {
    setActivePanel(null);
  }

  useEffect(() => {
    if (!activePanel) return;

    function handleKeyDown(event: KeyboardEvent) {
      if (event.key === "Escape") setActivePanel(null);
    }

    function handlePointerDown(event: PointerEvent) {
      const target = event.target as Node;

      // The TopBar counts as inside: its buttons toggle the panel themselves.
      if (panelRef.current?.contains(target)) return;
      if (topBarRef.current?.contains(target)) return;

      setActivePanel(null);
    }

    // Outside-click only for anchored rails; the analytics overlay covers the viewport.
    const anchored =
      activePanel === "search" ||
      activePanel === "history" ||
      activePanel === "events";

    document.addEventListener("keydown", handleKeyDown);
    if (anchored) document.addEventListener("pointerdown", handlePointerDown);

    return () => {
      document.removeEventListener("keydown", handleKeyDown);
      document.removeEventListener("pointerdown", handlePointerDown);
    };
  }, [activePanel, panelRef, topBarRef]);

  return { activePanel, toggle, close };
}
