# syntax=docker/dockerfile:1
# ---- build: test, type-check and bundle the React app
FROM node:22-alpine AS build
WORKDIR /app
COPY package.json package-lock.json ./
RUN npm ci --no-audit --no-fund
COPY . .
RUN npm test && npm run build

# ---- runtime: static files + reverse proxy
FROM nginx:1.27-alpine AS runtime
ENV GRAFANA_URL=https://localhost:3444
COPY nginx.conf.template /etc/nginx/templates/default.conf.template
RUN rm -f /etc/nginx/conf.d/default.conf
COPY --from=build /app/dist /usr/share/nginx/html
EXPOSE 8443
