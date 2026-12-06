(function () {
  window.__gloomBootFrameBuild = "1t106o9i6fdu8-1cyo21j0uxc4b";
  var root = document.getElementById("root");
  var skip = false;
  try { skip = !!(false); } catch (error) { skip = false; }
  if (!root || skip) return;
  var frame = null;
  try { frame = JSON.parse(localStorage.getItem("gloomberb.web.boot-frame.v1") || "null"); } catch (error) { frame = null; }
  var maxStyle = 20000;
  if (!frame || typeof frame !== "object" || typeof frame.html !== "string" || frame.html.length > 600000
    || typeof frame.rootStyle !== "string" || frame.rootStyle.length > maxStyle
    || typeof frame.bodyStyle !== "string" || frame.bodyStyle.length > maxStyle) frame = null;
  var scrub = function scrubBootFrame(container) {
  const droppedElements = [
    "script",
    "noscript",
    "style",
    "link",
    "meta",
    "base",
    "title",
    "template",
    "slot",
    "iframe",
    "frame",
    "frameset",
    "object",
    "embed",
    "applet",
    "param",
    "portal",
    "fencedframe",
    "img",
    "image",
    "picture",
    "source",
    "track",
    "video",
    "audio",
    "canvas",
    "math",
    "foreignobject",
    "use",
    "feimage",
    "animate",
    "animatemotion",
    "animatetransform",
    "animatecolor",
    "set",
    "discard",
    "mpath",
    "handler",
    "listener"
  ], droppedAttributes = [
    "src",
    "srcset",
    "srcdoc",
    "action",
    "formaction",
    "poster",
    "background",
    "ping",
    "lowsrc",
    "dynsrc",
    "data",
    "codebase",
    "classid",
    "archive",
    "longdesc",
    "usemap",
    "manifest",
    "is",
    "id",
    "name",
    "tabindex",
    "autofocus",
    "contenteditable",
    "value",
    "data-gloom-pane-id",
    "data-gloom-remote-node-id"
  ], fetchingStyle = /url\s*\(|image(-set)?\s*\(|\\|@import|expression\s*\(/i, scriptAddress = /^\s*(javascript|vbscript|data)\s*:/i, scrubElement = (element) => {
    for (const attribute of Array.from(element.attributes)) {
      const name = attribute.name.toLowerCase(), value = attribute.value;
      if (name.startsWith("on") || name.endsWith("href") || droppedAttributes.includes(name) || /url\s*\(/i.test(value) || scriptAddress.test(value) || name === "style" && fetchingStyle.test(value))
        element.removeAttribute(attribute.name);
    }
  }, self = container;
  if (self.nodeType === 1)
    scrubElement(self);
  for (const element of Array.from(container.querySelectorAll("*")))
    if (droppedElements.includes(element.localName.toLowerCase()))
      element.remove();
    else
      scrubElement(element);
};
  // Parsed in a template, whose content is inert: nothing in it loads or runs before the scrub.
  var template = document.createElement("template");
  var safeStyle = function (style) {
    var holder = template.content.ownerDocument.createElement("div");
    holder.setAttribute("style", style);
    scrub(holder);
    return holder.getAttribute("style") || "";
  };
  var overlay = document.createElement("div");
  overlay.id = "gloom-boot-frame";
  // A picture of the app: nothing in it takes focus, a click or a screen reader.
  overlay.setAttribute("inert", "");
  overlay.setAttribute("aria-hidden", "true");
  var rootStyle = frame ? safeStyle(frame.rootStyle) : "";
  var bodyStyle = frame ? safeStyle(frame.bodyStyle) : "";
  if (frame && frame.build === "1t106o9i6fdu8-1cyo21j0uxc4b"
    && Math.abs(frame.width - window.innerWidth) <= 1 && Math.abs(frame.height - window.innerHeight) <= 1) {
    if (rootStyle) document.documentElement.setAttribute("style", rootStyle);
    if (bodyStyle) document.body.setAttribute("style", bodyStyle);
    overlay.setAttribute("data-gloom-boot-frame", "layout");
    template.innerHTML = frame.html;
    scrub(template.content);
    overlay.appendChild(template.content);
  } else {
    // The default theme first, so a stored theme that names fewer colours still leaves every one set.
    var shellStyle = "--gloom-bg: #000000; --gloom-panel: #0a0a0a; --gloom-border: #333333; --gloom-border-focused: #ffffff; --gloom-text: #cccccc; --gloom-text-dim: #7b7b7b; --gloom-text-bright: #ffffff; --gloom-text-muted: #6a6a6a; --gloom-positive: #00cc66; --gloom-negative: #ff3333; --gloom-neutral: #888888; --gloom-warning: #ddaa00; --gloom-header: #1a1a1a; --gloom-header-text: #ffffff; --gloom-selected: #3d3d3d; --gloom-selected-text: #ffffff; --gloom-command-bg: #0a0a0a; --gloom-command-border: #cccccc; --gloom-hover-bg: #1f1f1f; --gloom-surface-raised: #090909; --gloom-surface-sunken: #000000; --gloom-control-border: #585858; --gloom-accent: #ffffff; --gloom-link: #cccccc; --gloom-link-hover: #ffffff; --gloom-error: #ff3333; --gloom-locked: #7b7b7b; --gloom-placeholder: #6a6a6a;";
    var themeStyle = [shellStyle, rootStyle].join(" ").trim();
    if (themeStyle && !document.documentElement.getAttribute("style")) document.documentElement.setAttribute("style", themeStyle);
    if (bodyStyle) document.body.setAttribute("style", bodyStyle);
    overlay.setAttribute("data-gloom-boot-frame", "shell");
    overlay.innerHTML = '<div class="gloom-boot-header"></div><div class="gloom-boot-status"></div>';
  }
  root.parentNode.insertBefore(overlay, root.nextSibling);
  var scrolled = overlay.querySelectorAll("[data-gloom-boot-scroll]");
  for (var index = 0; index < scrolled.length; index += 1) {
    var offset = scrolled[index].getAttribute("data-gloom-boot-scroll").split(",");
    scrolled[index].scrollTop = Number(offset[0]) || 0;
    scrolled[index].scrollLeft = Number(offset[1]) || 0;
  }
})();
