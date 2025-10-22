# save_hits.py
from neo4j import GraphDatabase
import pandas as pd

URI = "bolt://localhost:7687"
AUTH = ("neo4j", "strazhpass")

# ← ここに、いま使っている「機械抽出オールインワン」クエリをそのまま貼る
CYPHER = r"""
WITH toLower($needle) AS ln, $exact AS exact
CALL {
  WITH ln, exact
  MATCH (p:Project)-[:DEPENDS_ON]->(pkg:Package)
  WHERE ( exact AND toLower(toString(pkg.name)) = ln )
     OR (NOT exact AND toLower(toString(pkg.name)) CONTAINS ln)
  RETURN 'dependency' AS kind, p.name AS project,
         NULL AS file, NULL AS class, NULL AS method,
         NULL AS targetClass, NULL AS targetMethod
  UNION ALL
  WITH ln, exact
  MATCH (owner:Class)-[:HAVE]->(caller:Method)-[:INVOKE]->(callee:Method)<-[:HAVE]-(libClass:Class)
  WHERE ANY(field IN [
          toLower(toString(libClass.fullName)),
          toLower(toString(libClass.name)),
          toLower(toString(callee.fullName)),
          toLower(toString(callee.name))
        ] WHERE (exact AND field = ln) OR (NOT exact AND field CONTAINS ln))
  OPTIONAL MATCH (owner)-[:DECLARED_AT]->(f:File)<-[:INCLUDED_IN*]-(p:Project)
  RETURN 'invoke' AS kind, p.name AS project,
         coalesce(f.fullName,f.name) AS file, owner.name AS class, caller.name AS method,
         coalesce(libClass.fullName,libClass.name) AS targetClass,
         coalesce(callee.fullName,callee.name)     AS targetMethod
  UNION ALL
  WITH ln, exact
  MATCH (owner:Class)-[:HAVE]->(caller:Method)-[:CONSTRUCT]->(libClass:Class)
  WHERE ANY(field IN [
          toLower(toString(libClass.fullName)),
          toLower(toString(libClass.name))
        ] WHERE (exact AND field = ln) OR (NOT exact AND field CONTAINS ln))
  OPTIONAL MATCH (owner)-[:DECLARED_AT]->(f:File)<-[:INCLUDED_IN*]-(p:Project)
  RETURN 'construct' AS kind, p.name AS project,
         coalesce(f.fullName,f.name) AS file, owner.name AS class, caller.name AS method,
         coalesce(libClass.fullName,libClass.name) AS targetClass, NULL AS targetMethod
  UNION ALL
  WITH ln, exact
  MATCH (c:Class)-[:OF_TYPE]->(t)
  WHERE ANY(field IN [
          toLower(toString(t.fullName)),
          toLower(toString(t.name))
        ] WHERE (exact AND field = ln) OR (NOT exact AND field CONTAINS ln))
  OPTIONAL MATCH (c)-[:DECLARED_AT]->(f:File)<-[:INCLUDED_IN*]-(p:Project)
  RETURN 'inherit/implement' AS kind, p.name AS project,
         coalesce(f.fullName,f.name) AS file, c.name AS class, NULL AS method,
         coalesce(t.fullName,t.name) AS targetClass, NULL AS targetMethod
  UNION ALL
  WITH ln, exact
  MATCH (owner:Class)-[:HAVE]->(m:Method)
  WHERE ANY(field IN [
          toLower(toString(m.fullName)),
          toLower(toString(m.name)),
          toLower(toString(m.returnType)),
          toLower(toString(m.arguments))
        ] WHERE (exact AND field = ln) OR (NOT exact AND field CONTAINS ln))
  OPTIONAL MATCH (owner)-[:DECLARED_AT]->(f:File)<-[:INCLUDED_IN*]-(p:Project)
  RETURN 'method-meta' AS kind, p.name AS project,
         coalesce(f.fullName,f.name) AS file, owner.name AS class, m.name AS method,
         NULL AS targetClass, NULL AS targetMethod
  UNION ALL
  WITH ln, exact
  MATCH (c:Class)
  WHERE ANY(field IN [
          toLower(toString(c.fullName)),
          toLower(toString(c.name))
        ] WHERE (exact AND field = ln) OR (NOT exact AND field CONTAINS ln))
  OPTIONAL MATCH (c)-[:DECLARED_AT]->(f:File)<-[:INCLUDED_IN*]-(p:Project)
  RETURN 'class-meta' AS kind, p.name AS project,
         coalesce(f.fullName,f.name) AS file, c.name AS class, NULL AS method,
         NULL AS targetClass, NULL AS targetMethod
}
RETURN kind, project, file, class, method, targetClass, targetMethod
ORDER BY project, file, class, method, kind
"""

def run_and_save(needle: str, exact: bool, out_csv: str):
    driver = GraphDatabase.driver(URI, auth=AUTH)
    with driver.session() as session:
        # 公式が推奨する単発クエリ実行API（内部でトランザクション管理）
        # https://neo4j.com/docs/python-manual/current/transactions/
        records, _, _ = session.execute_query(
            CYPHER,
            needle=needle,
            exact=exact
        )
    # records は neo4j.Record のリスト → DataFrameに変換
    rows = [r.data() for r in records]
    df = pd.DataFrame(rows, columns=[
        "kind","project","file","class","method","targetClass","targetMethod"
    ])
    df.to_csv(out_csv, index=False)
    print(f"saved: {out_csv}  rows={len(df)}")

if __name__ == "__main__":
    # 例: JwtBearer の差し替え候補を CSV へ
    run_and_save("Microsoft.AspNetCore.Authentication.JwtBearer", False, "hits_jwtbearer.csv")
