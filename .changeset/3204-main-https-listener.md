---
"Agentweaver.Identity": patch
"Agentweaver.Environment": patch
"Agentweaver.Projects.Config": patch
---

Promote a single valid HTTPS hosting URL (`ASPNETCORE_URLS` / `urls`, including `+` and `*` wildcard binds) into `Kestrel:Endpoints:MainHttps:Url` on the shared `KestrelEndpointComposition` loader in Environment and Projects & Config when registered provider or loopback CRL listeners would otherwise hide the main HTTPS port.
