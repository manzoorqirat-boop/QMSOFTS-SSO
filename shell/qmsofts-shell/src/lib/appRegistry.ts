import type { AppDefinition } from "../types";

// The suite registry. A tile renders only if the signed-in user holds the
// matching `qms_app` entitlement. URLs come from env so each environment
// (preview/prod) points tiles at the right deployed app.
//
// Set in Railway / .env:
//   VITE_QMS_URL=https://qms.qmsofts.com
//   VITE_DOCM_URL=https://docm.qmsofts.com
//   VITE_PARAKH_URL=https://parakh.qmsofts.com
//   VITE_ERES_URL=https://eres.qmsofts.com
//
// A tile simply opens the app. The app sees it has no session and sends the
// browser back here to /?authorize=1..., which this Portal answers at once
// because the user is already signed in: one sign-in for every app, and no
// token ever travels in a URL.
export const APP_REGISTRY: AppDefinition[] = [
  {
    key: "qms",
    name: "QMS",
    tagline: "Deviations, CAPA, Change Control, Training",
    url: import.meta.env.VITE_QMS_URL ?? "#",
    glyph: "Q",
  },
  {
    key: "docm",
    name: "DocM",
    tagline: "Controlled Documents",
    url: import.meta.env.VITE_DOCM_URL ?? "#",
    glyph: "D",
  },
  {
    key: "parakh",
    name: "Parakh",
    tagline: "Supplier Quality Management",
    url: import.meta.env.VITE_PARAKH_URL ?? "#",
    glyph: "P",
  },
  {
    key: "eres",
    name: "ERES Manager",
    tagline: "Electronic Records & Signatures",
    url: import.meta.env.VITE_ERES_URL ?? "#",
    glyph: "E",
  },
];
