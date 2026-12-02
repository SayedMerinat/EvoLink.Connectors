# EvoLink.Connectors

Connecteurs **natifs Ortolan** qui remplacent la logique d'EvoBus : SQL, Odoo 17, M-Files, DocSeries, ainsi que les
transformers et conditions. Ils sont réécrits proprement :
- synchronisation complète (création, mise à jour, suppression) ;
- aucun état statique partagé ;
- erreurs levées au lieu d'être avalées dans les journaux ;
- secrets chiffrés ou pris dans le coffre ;
- testés sans serveur grâce à des passerelles simulées.

Chaque connecteur est un **plugin** que le serveur Ortolan charge au démarrage. Les deux dépôts restent indépendants.

| Projet | Alias |
|---|---|
| `EvoLink.Connectors.Sql` | `sql-provider`, `sql-synchroniser`, `sql-lookup` |
| `EvoLink.Connectors.Odoo` | `odoo-provider`, `odoo-synchroniser`, `odoo-id-lookup` |
| `EvoLink.Odoo.Client` | Client Odoo 17 JSON-RPC indépendant d'Ortolan (remplace `EvoLink.Odoo.API`, réutilisable par EvoBus) : voir [son README](src/EvoLink.Odoo.Client/README.md) |
| `EvoLink.Connectors.MFiles` (Windows, API COM) | `mfiles-provider`, `mfiles-synchroniser`, `mfiles-user-lookup`, `mfiles-value-lookup` |
| `EvoLink.Connectors.DocSeries` | `docseries-writer` (création seule : l'API DocSeries 1.1.0 ne permet ni recherche par champ, ni mise à jour, ni suppression) |
| `EvoLink.Connectors.Transformers` | `arithmetic`, `composite`, `conditional`, `if-then-else`, `csv-lookup`, `path-segment`, `md5-hash`, `file-info`, `aggregate`, `regex-aggregate`, `regex-extract` ; conditions `arithmetic-condition`, `date-condition`, `file-size`, `contains`, `property-compare` |
| `EvoLink.Connectors.Common` | `ValueConverter`, `FieldMapping`, `ConnectorGuard` (partagés) |

Les règles de conception sont décrites dans [docs/CONVENTIONS.md](docs/CONVENTIONS.md).

Pour remplacer les outils OdooToolbox (`odootosql`, `sqltoodoo`), voir [docs/ODOOTOOLBOX.md](docs/ODOOTOOLBOX.md) : configurations
complètes et options de compatibilité (création de table, relations au format `[5, 'Nom']`, NULL qui ne vide pas Odoo,
nouvelles tentatives de lecture), toutes désactivées par défaut.

## Ce qui n'est pas encore vérifié

Les 347 tests passent sur des passerelles simulées (SQLite réel pour SQL, et SQL Server LocalDB pour la création de table quand elle est installée). Sur l'instance Ortolan de test, les 5 plugins
se chargent ensemble (68 types de modules) et une synchronisation SQL, une chaîne de transformers et l'échec propre d'une
connexion M-Files (classé « source inaccessible ») ont été exécutés. Les connecteurs Odoo et SQL ont été essayés sur une
instance Odoo 17 de développement (export de 369 714 articles, import de contacts, voir [docs/ODOOTOOLBOX.md](docs/ODOOTOOLBOX.md)).
**Aucun appel n'a encore été fait contre un vrai coffre M-Files** : à valider sur un environnement de test (points précis listés dans
les commentaires des passerelles `ComMFilesGateway`, `OdooJsonRpcClient`, `DocSeriesGateway`).

`docseries-writer` a été essayé sur un serveur DocSeries de développement. Observé : `content-type/list` ne renvoie que les types
sur lesquels l'utilisateur a des droits (le message « introuvable » liste ceux qu'il voit), et les types de champ sont 0 = texte,
1 = date, 2 = nombre, 3 = liste statique, 4 = table externe, 6 = table interne. Une date doit être envoyée au format `dateFormat`
(défaut `dd.MM.yyyy`, jj.mm.aaaa) : une date écrite en texte (`2023-11-08`, `08.11.2023`, ISO avec heure...) est relue et
reformatée, une valeur illisible met l'entité en échec.

Différences de comportement volontaires avec EvoBus à connaître pour une migration : `md5-hash` (ordre et format des
valeurs, le hash peut différer), `file-info` (`FILE-ExcludedName`, `FILE-NumberParentFolders`, `FILE-ReadableSize`),
`file-size` (comparaison exacte). Le connecteur M-Files cible `net10.0-windows` (l'interop COM n'existe que sous Windows).

## Compiler

Les dépôts `Ortolan` et `EvoLink.Connectors` doivent être côte à côte, car les connecteurs référencent `Ortolan.Core`. Pour un autre emplacement, ajoute `/p:OrtolanRoot=...`.

```bash
dotnet build EvoLink.Connectors.slnx
```

```bash
dotnet test EvoLink.Connectors.slnx
```

Chaque connecteur est copié dans `artifacts/plugins/<Nom>/`, avec ses dépendances mais sans `Ortolan.Core`, qui est partagé avec le serveur.

## Utiliser les connecteurs dans Ortolan

Le serveur charge les plugins listés dans `Ortolan:Plugins` (fichier `appsettings.json`). Chaque entrée est un dossier organisé comme `<Nom>/<Nom>.dll`, ou le chemin direct d'une DLL.

- **En développement**, `appsettings.Development.json` pointe déjà sur `../../../EvoLink.Connectors/artifacts/plugins`. Il suffit de compiler les connecteurs puis de redémarrer le serveur.
- **En production**, copie les dossiers de `artifacts/plugins` dans le dossier `plugins` du serveur.

Au démarrage, le journal indique chaque plugin chargé ou l'erreur rencontrée. Les nouveaux modules apparaissent ensuite dans `ortolan modules` et dans la page **Modules** de la GUI.

Exemple de synchronisation vers SQL Server :

```json
{ "$type": "sql-synchroniser", "engine": "SqlServer", "connectionString": "@vault:sql.erp", "table": "dbo.Clients",
  "fields": { "id": "NoClient", "nom": "RaisonSociale" }, "softDeleteColumn": "Supprime" }
```

## Créer un enregistrement puis le référencer

Cas typique : importer des produits Odoo dans une table `Produit`, puis des articles dans une table `Article`, dont la colonne
`ProduitId` pointe sur l'`ID` généré par la base pour le produit.

Les identifiants des enregistrements de la cible sont donnés aux entités dans leurs métadonnées : `odoo.id`, `mfiles.objectId`,
et `sql.id` pour une table dont la colonne générée est déclarée dans `identityColumn`. Ils sont donnés que l'enregistrement
soit créé, mis à jour ou déjà à jour. Les modules suivants les lisent avec `copy-property` (`"from": "meta:sql.id"`) ou
`set-property` (`{meta:sql.id}`).

Deux façons de faire :

- **Même flux** : chaque entité crée d'abord son produit, puis son article. `"identityProperty": "ProduitId"` place l'ID
  du produit dans une propriété, et le synchroniser de l'article l'écrit tel quel.
- **Deux imports fusionnés** (un article par produit) : le second provider, avec `"mergeOn": ["Reference"]`, ajoute les
  données d'article aux entités des produits. `identityProperty` y a déjà placé l'ID du produit. Voir « Fusion de providers »
  dans `docs/ARCHITECTURE.md` d'Ortolan.
- **Deux imports séparés** (plusieurs articles par produit) : les articles viennent d'un autre modèle Odoo et désignent
  leur produit par son identifiant Odoo. `sql-lookup` retrouve l'`ID` local du produit d'après cet identifiant (exemple ci-dessous).

La clé de synchronisation est l'identifiant de la source (`OdooId`, colonne unique), jamais la colonne générée : la
synchronisation reste rejouable, et un job repris retrouve le produit créé par la tentative interrompue.

```jsonc
{
  "name": "Odoo → Produits et articles",
  "sync": { "keyFields": ["OdooId"], "defaultMode": "Full" },
  "stages": [
    { "name": "Produits", "modules": [
      { "$type": "odoo-provider", "url": "https://societe.odoo.com", "database": "societe", "username": "ortolan",
        "apiKey": "@vault:odoo#ApiKey", "model": "product.template",
        "fields": { "OdooId": "id", "Nom": "name" }, "onlyMappedFields": true },
      { "$type": "sql-synchroniser", "engine": "SqlServer", "connectionString": "@vault:sql.erp", "table": "dbo.Produit",
        "identityColumn": "ID" } ] },
    { "name": "Articles", "modules": [
      // Le flux contient encore les produits : il est vidé avant de lire les articles.
      { "$type": "filter", "exclude": true, "condition": { "$type": "has-value", "property": "OdooId" } },
      { "$type": "odoo-provider", "url": "https://societe.odoo.com", "database": "societe", "username": "ortolan",
        "apiKey": "@vault:odoo#ApiKey", "model": "product.product",
        "fields": { "OdooId": "id", "Code": "default_code", "ProduitOdooId": "product_tmpl_id" }, "onlyMappedFields": true },
      { "$type": "sql-lookup", "engine": "SqlServer", "connectionString": "@vault:sql.erp", "table": "dbo.Produit",
        "sourceProperty": "ProduitOdooId", "lookupColumn": "OdooId", "resultColumn": "ID", "targetProperty": "ProduitId",
        "failWhenNotFound": true },
      { "$type": "sql-synchroniser", "engine": "SqlServer", "connectionString": "@vault:sql.erp", "table": "dbo.Article",
        "identityColumn": "ID", "fields": { "OdooId": "OdooId", "Code": "Code", "ProduitId": "ProduitId" }, "onlyMappedFields": true } ] }
  ]
}
```

`identityColumn` n'est jamais écrite ni comparée, et ne peut pas être un champ clé. Sa valeur est relue par la clé après
l'insertion : cela fonctionne avec tous les moteurs (IDENTITY, AUTO_INCREMENT, séquence, valeur par défaut, déclencheur),
y compris dans une transaction (`useTransaction`).

## Miroir Odoo : archiver au lieu de supprimer, et réactiver

En mode `Mirror`, `odoo-synchroniser` supprime les enregistrements de son périmètre (`filters` / `domain`) absents de la
source. Pour des produits, déjà utilisés dans des devis ou des factures, on archive plutôt :

- `"archiveInsteadOfDelete": true` : un enregistrement absent de la source est archivé (`active = false`).
- `"reactivateArchived": true` (avec le précédent) : les enregistrements archivés sont lus aussi. Celui qui revient dans la
  source est **réactivé** au lieu d'être recréé en double ; ceux qui restent absents ne sont pas réécrits à chaque passage.
  Quand un enregistrement actif et un archivé ont la même clé, c'est l'actif qui est synchronisé.

Le périmètre doit inclure les enregistrements archivés à retrouver. Exemple (export Concerto, produits fournis par Alltron
et ALSO) : un produit archivé a perdu ses entrées fournisseurs, le domaine ajoute donc les produits archivés qui ont un
numéro fabricant ; seuls ceux présents dans l'export sont gardés.

```jsonc
{ "$type": "odoo-synchroniser", "model": "product.template", "keyFields": ["ManufacturerNumber"],
  "domain": "[\"|\", [\"seller_ids.partner_id\", \"in\", [7242, 5806]], \"&\", [\"active\", \"=\", false], [\"x_studio_numero_fabricant\", \"!=\", false]]",
  "fields": { "ManufacturerNumber": "x_studio_numero_fabricant", "ProductDescription": "name" }, "onlyMappedFields": true,
  "archiveInsteadOfDelete": true, "reactivateArchived": true }
```

En `Mirror`, les enregistrements archivés ou supprimés repartent dans le flux après le synchroniser : un `filter` sur une
propriété de la source (ex. `has-value` sur `DistributorPartNumber`) les retire avant les modules suivants.

### Doublons dans Odoo

Quand plusieurs enregistrements du périmètre ont la même clé, seul le premier lu (le plus petit `id`) est synchronisé ; les
autres ne sont ni mis à jour ni supprimés, et leurs valeurs vieillissent. `"deleteTargetDuplicates": true` les supprime en
mode `Mirror` (ou les archive avec `archiveInsteadOfDelete`). Avec `reactivateArchived`, un enregistrement archivé qui a la
même clé qu'un actif n'est pas un doublon : il reste archivé, sans être réécrit.

À activer seulement quand la clé identifie vraiment un enregistrement. Exemple : sur les entrées fournisseurs
(`product.supplierinfo`, clé produit + fournisseur + code distributeur), les copies créées par un ancien import sont
supprimées. Sur les produits, un même numéro fabricant peut désigner plusieurs produits de fabricants différents : l'option
les archiverait.
