FROM mcr.microsoft.com/dotnet/sdk:8.0 AS build
WORKDIR /src
COPY . .
RUN dotnet publish src/OperacoesPrediais.Api/OperacoesPrediais.Api.csproj -c Release -o /out /p:UseAppHost=false

FROM mcr.microsoft.com/dotnet/aspnet:8.0
WORKDIR /app
COPY --from=build /out .
ENV ASPNETCORE_URLS=http://+:8080
ENV Database__Provider=Postgres
ENV Lab__RedisEnabled=true
EXPOSE 8080
ENTRYPOINT ["dotnet", "OperacoesPrediais.Api.dll"]
