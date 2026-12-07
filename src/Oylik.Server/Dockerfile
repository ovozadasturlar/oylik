# Build konteksti — repo ildizi:  docker build -f src/Oylik.Server/Dockerfile .
# Tasvirlar aniq tegga qotirilgan (3h): yangilash — teglarni shu yerda almashtirib, sinab (docs/server-postgres.md §1 «Tasvirlar»).
# -noble — Ubuntu 24.04 (pastdagi apt paketi shu distributivdan); sdk — 4xx tasmasi, runtime — aspnet bilan bir xil patch.
FROM mcr.microsoft.com/dotnet/sdk:10.0.404-noble AS build
WORKDIR /src
COPY Directory.Build.props ./
# Server loyiha bog'lanishlari (Oylik.Server.csproj ProjectReference) bilan bir xil bo'lsin — Core B1 (05.12) dan beri
COPY src/Oylik.Contracts/Oylik.Contracts.csproj src/Oylik.Contracts/
COPY src/Oylik.Core/Oylik.Core.csproj src/Oylik.Core/
COPY src/Oylik.Server/Oylik.Server.csproj src/Oylik.Server/
RUN dotnet restore src/Oylik.Server/Oylik.Server.csproj
COPY src/Oylik.Contracts/ src/Oylik.Contracts/
COPY src/Oylik.Core/ src/Oylik.Core/
COPY src/Oylik.Server/ src/Oylik.Server/
RUN dotnet publish src/Oylik.Server/Oylik.Server.csproj -c Release -o /app --no-restore

FROM mcr.microsoft.com/dotnet/aspnet:10.0.15-noble
# Ubuntu 24.04 asosida. Npgsql startda GSSAPI'ni sinaydi — kutubxona bo'lmasa logda "Cannot load library libgssapi_krb5.so.2".
RUN apt-get update \
    && apt-get install -y --no-install-recommends libgssapi-krb5-2 \
    && rm -rf /var/lib/apt/lists/*
WORKDIR /app
COPY --from=build /app ./
# Baza — PostgreSQL: ulanish satri ConnectionStrings__Oylik env orqali, parol — PGPASSWORD env'da, satrda emas (docker-compose.yml).
# Port 1024 dan katta — root'siz ochiladi.
ENV ASPNETCORE_HTTP_PORTS=5000
EXPOSE 5000
# Root'siz (3h): aspnet tasviridagi `app` foydalanuvchisi (APP_UID=1654). Server diskka yozmaydi (ma'lumot — PostgreSQL'da);
# /app — root'niki, faqat o'qiladi. Server konteyneriga volume ulanmaydi — eski (root) o'rnatmadan yangilashda egalik muammosi yo'q.
USER $APP_UID
# Sog'liq: tasvirda curl/wget yo'q — bash /dev/tcp bilan GET /api/health; javob 200 va "status":"ok" bo'lsa sog'lom.
# Port — ASPNETCORE_HTTP_PORTS ning birinchisi. Birinchi ishga tushishda migratsiyalar bor — start-period 60 s.
HEALTHCHECK --interval=30s --timeout=5s --start-period=60s --retries=3 \
    CMD ["bash", "-c", "p=${ASPNETCORE_HTTP_PORTS:-5000}; exec 3<>/dev/tcp/127.0.0.1/${p%%[;,]*} && printf 'GET /api/health HTTP/1.0\\r\\nHost: localhost\\r\\n\\r\\n' >&3 && r=$(timeout 4 cat <&3) && [[ $r == HTTP/1.?' 200 '* && $r == *'\"status\":\"ok\"'* ]]"]
ENTRYPOINT ["dotnet", "Oylik.Server.dll"]
