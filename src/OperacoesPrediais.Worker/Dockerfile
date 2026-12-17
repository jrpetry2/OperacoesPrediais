FROM mcr.microsoft.com/dotnet/sdk:8.0 AS build
WORKDIR /src
COPY . .
RUN dotnet publish src/OperacoesPrediais.Worker/OperacoesPrediais.Worker.csproj -c Release -o /out /p:UseAppHost=false

FROM mcr.microsoft.com/dotnet/aspnet:8.0
WORKDIR /app
COPY --from=build /out .
ENV Database__Provider=Postgres
ENTRYPOINT ["dotnet", "OperacoesPrediais.Worker.dll"]
