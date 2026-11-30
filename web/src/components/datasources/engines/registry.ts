import type { Component } from 'vue';
import type { DbEngine } from '@/api/types';
import SqlServerFormView from './SqlServerFormView.vue';
import MySqlFormView from './MySqlFormView.vue';
import DorisFormView from './DorisFormView.vue';
import OracleFormView from './OracleFormView.vue';
import PostgresFormView from './PostgresFormView.vue';
import HttpApiFormView from './HttpApiFormView.vue';

/**
 * 数据源专属视图注册表：
 * 根据选中的 DbEngine 动态挂载对应视图组件，确保每种数据源拥有独立的视图与视图模型实例。
 */
export const ENGINE_FORM_VIEWS: Record<DbEngine, Component> = {
  SqlServer: SqlServerFormView,
  MySql: MySqlFormView,
  Doris: DorisFormView,
  Oracle: OracleFormView,
  Postgres: PostgresFormView,
  HttpApi: HttpApiFormView,
};
