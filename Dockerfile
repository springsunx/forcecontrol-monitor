FROM node:22-bookworm-slim

WORKDIR /app
COPY dashboard/server.js ./
COPY dashboard/public ./public
USER node
EXPOSE 8786
HEALTHCHECK --interval=15s --timeout=3s --start-period=5s CMD ["node", "-e", "fetch('http://127.0.0.1:' + (process.env.WEB_PORT || '8786') + '/healthz').then(r => { if (!r.ok) process.exitCode = 1 }).catch(() => { process.exitCode = 1 })"]
CMD ["node", "server.js"]
