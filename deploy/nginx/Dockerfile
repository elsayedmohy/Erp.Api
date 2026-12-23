# nginx with the portal inside. "portal" is a second build context: the ERP-Portal checkout (compose.prod.yaml).
FROM node:24-alpine AS portal-build
WORKDIR /portal
COPY --from=portal package.json package-lock.json ./
RUN npm ci --no-audit --no-fund
COPY --from=portal angular.json tsconfig.json tsconfig.app.json ./
COPY --from=portal public ./public
COPY --from=portal src ./src
# "production" is the public demo; compose.prod.yaml asks for "production,company", the real portal.
ARG PORTAL_CONFIGURATION=production
RUN npx ng build --configuration "$PORTAL_CONFIGURATION" --output-path /out

FROM nginx:1.27-alpine
COPY nginx.conf /etc/nginx/nginx.conf
COPY --from=portal-build /out/browser /usr/share/nginx/html
