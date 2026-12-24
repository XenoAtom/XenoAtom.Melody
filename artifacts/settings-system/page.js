// Everything of the page can be read without this script. It colors the code, turns the
// files of the example into tabs, plays the two changes and follows the reader in the contents.
"use strict";
document.documentElement.classList.add("js");

// ---------------------------------------------------------------- colors of the code
const grammars = {
  csharp: [
    ["c", /\/\/.*/y],
    ["s", /\$?"(?:\\.|[^"\\\n])*"/y],
    ["n", /\b\d[\d_]*(?:\.\d+)?\b/y],
    ["k", /\b(?:public|private|internal|sealed|partial|static|readonly|async|await|return|using|namespace|class|interface|record|new|typeof|required|void|get|init|true|false|null|string|int|bool|var)\b/y],
    ["t", /(?<=\b(?:class|record|interface|new) )[A-Z]\w*/y],
    ["t", /(?<=\[|\[[^\]\n]*, )[A-Z]\w*(?=[(\]])/y],
    ["", /(?<=[\w>\]?] )[A-Z]\w*(?= \{ get)/y],
    ["m", /[A-Z]\w*(?=(?:<[\w[\], ]+>)?\()|[A-Z]\w*Async\b/y],
    ["", /(?<=\.)[A-Z]\w*/y],
    ["", /(?<=[\w>\]?)] )[A-Z]\w*(?=[,);]| =)/y],
    ["", /(?<=,\s+)[A-Z]\w*(?= =)|[A-Z]\w*(?=:)/y],
    ["t", /[A-Z]\w*/y],
    ["", /\w+|[\s\S]/y],
  ],
  json: [
    ["k", /"(?:\\.|[^"\\])*"(?=\s*:)/y],
    ["s", /"(?:\\.|[^"\\])*"/y],
    ["n", /-?\b\d+(?:\.\d+)?\b|\b(?:true|false|null)\b/y],
    ["", /\w+|[\s\S]/y],
  ],
};

for (const code of document.querySelectorAll("code[data-lang]")) {
  const rules = grammars[code.dataset.lang];
  if (!rules) continue;
  const text = code.textContent;
  const result = document.createDocumentFragment();
  let plain = "";
  const flush = () => { if (plain) result.append(plain); plain = ""; };
  for (let at = 0; at < text.length;) {
    for (const [name, pattern] of rules) {
      pattern.lastIndex = at;
      const match = pattern.exec(text);
      if (!match) continue;
      if (name) {
        flush();
        const span = document.createElement("span");
        span.className = name;
        span.textContent = match[0];
        result.append(span);
      } else {
        plain += match[0];
      }
      at += match[0].length;
      break;
    }
  }
  flush();
  code.replaceChildren(result);
}

// ---------------------------------------------------------------- the files of the example
for (const tabs of document.querySelectorAll(".tabs")) {
  const buttons = [...tabs.querySelectorAll("[role=tab]")];
  const select = (chosen, focus) => {
    for (const button of buttons) {
      const on = button === chosen;
      button.setAttribute("aria-selected", String(on));
      button.tabIndex = on ? 0 : -1;
      document.getElementById(button.getAttribute("aria-controls")).hidden = !on;
    }
    if (focus) chosen.focus();
  };
  tabs.addEventListener("click", (e) => { const b = e.target.closest("[role=tab]"); if (b) select(b); });
  tabs.addEventListener("keydown", (e) => {
    const at = buttons.indexOf(document.activeElement);
    if (at < 0) return;
    const to = { ArrowRight: at + 1, ArrowLeft: at - 1, Home: 0, End: buttons.length - 1 }[e.key];
    if (to === undefined) return;
    e.preventDefault();
    select(buttons[(to + buttons.length) % buttons.length], true);
  });
  select(buttons[0]);
}

// ---------------------------------------------------------------- play the two changes
const trial = document.getElementById("trial");
const play = document.getElementById("play");
if (trial && play) {
  const reveal = document.getElementById("reveal-rect");
  const head = document.getElementById("playhead");
  const steps = [...trial.querySelectorAll(".steps li")];
  const view = trial.querySelector(".scroll"), width = trial.querySelector("svg.score").viewBox.baseVal.width;
  const from = +head.getAttribute("x1"), full = +reveal.getAttribute("width"), left = +reveal.getAttribute("x");
  const starts = [0, 12, 18.5, 48.5, 58, 79]; // when each step begins, in percent of the time
  const seconds = 14;
  const calm = matchMedia("(prefers-reduced-motion: reduce)");
  let frame = 0;

  const show = (percent, line) => {
    const x = from + (left + full - 6 - from) * line / 100;
    reveal.setAttribute("width", Math.max(0, x - left));
    head.setAttribute("x1", x);
    head.setAttribute("x2", x);
    const now = starts.findLastIndex((s) => percent >= s);
    steps.forEach((li, i) => li.classList.toggle("now", i === now));
    // On a narrow screen the drawing moves with the line
    view.scrollLeft = x / width * view.scrollWidth - view.clientWidth * .7;
  };
  const stop = () => {
    cancelAnimationFrame(frame);
    frame = 0;
    trial.classList.remove("playing");
    reveal.setAttribute("width", full);
    steps.forEach((li) => li.classList.remove("now"));
    play.setAttribute("aria-pressed", "false");
    play.textContent = "Play the change";
  };
  play.addEventListener("click", () => {
    if (frame) { stop(); return; }
    trial.classList.add("playing");
    play.setAttribute("aria-pressed", "true");
    play.textContent = "Stop";
    let begin;
    const tick = (time) => {
      begin ??= time;
      let percent = (time - begin) / (seconds * 10);
      if (percent >= 112) { stop(); return; } // the last step stays for a moment
      percent = Math.min(100, percent);
      // Without motion, the line stands at the end of the step
      show(percent, calm.matches ? starts.find((s) => s > percent) ?? 100 : percent);
      frame = requestAnimationFrame(tick);
    };
    frame = requestAnimationFrame(tick);
  });
}

// ---------------------------------------------------------------- where the reader is
const links = new Map([...document.querySelectorAll(".toc a")].map((a) => [a.hash.slice(1), a]));
const contents = document.querySelector(".toc details");
if (contents) {
  const wide = matchMedia("(min-width: 68.01rem)");
  const fit = () => { contents.open = wide.matches; };
  wide.addEventListener("change", fit);
  fit();
}
const watcher = new IntersectionObserver((entries) => {
  for (const entry of entries) {
    if (!entry.isIntersecting) continue;
    for (const a of links.values()) a.removeAttribute("aria-current");
    links.get(entry.target.id)?.setAttribute("aria-current", "true");
  }
}, { rootMargin: "-15% 0px -80% 0px" });
for (const id of links.keys()) {
  const section = document.getElementById(id);
  if (section) watcher.observe(section);
}
